using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// عداد جهاز جلسة الموظف (0330): الجهاز والكمية ووحدات العداد خلايا منفصلة،
/// والوحدات تسمع في حركة عداد تقرير الشفت وفي إدارة الأجهزة مسودة ثم قراءة
/// عند اعتماد المراجعة، بلا تكرار عند إعادة الفتح والاعتماد.
/// </summary>
public sealed partial class EmployeeSessionTests
{
    private async Task<Guid> CreateMeterAssetAsync(string suffix, Guid branch,
        decimal current = 0)
    {
        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO asset_categories
                (id, code, name_ar, depreciation_method, useful_life_months, is_metered)
            VALUES (@id, @code, 'تصنيف عداد جلسات', 'LINEAR', 60, true)
            """, new { id = categoryId, code = "ES-AC-" + suffix });
        await connection.ExecuteAsync("""
            INSERT INTO fixed_assets
                (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered,
                 meter_type, current_meter_value)
            VALUES (@id, @code, @name, @category, @branch, current_date, 1000,
                    true, 'UNITS', @current)
            """, new
        {
            id = assetId, code = "ES-AS-" + suffix, name = "جهاز جلسات " + suffix,
            category = categoryId, branch, current
        });
        return assetId;
    }

    private static async Task<decimal> CurrentMeterAsync(Guid assetId)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<decimal>(
            "SELECT current_meter_value FROM fixed_assets WHERE id = @id",
            new { id = assetId });
    }

    [Fact]
    public async Task Metered_session_heard_in_shift_report_and_asset_management()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("21");
        var assetId = await CreateMeterAssetAsync("21", f.Branch);
        var secondAssetId = await CreateMeterAssetAsync("21B", f.Branch);
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE items SET is_metered = true WHERE id = @id",
                new { id = f.ServiceId });
        }

        // الكمية 2 لقيمة الجلسة، ووحدات العداد 350 لاستهلاك الجهاز — مستقلتان.
        var session = await _db.EmployeeSessions().CreateAsync(actor,
            new EmployeeSessionInput
            {
                BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = f.ServiceId,
                Quantity = 2, UnitPrice = 200m, DocDate = DateTime.Today,
                CartToken = Guid.CreateVersion7(),
                MeteredAssetId = assetId, MeterUnits = 350m
            });
        Assert.Equal(400m, session.TotalAmount);
        Assert.Equal(350m, session.MeterUnits);
        Assert.Equal(assetId, session.MeteredAssetId);

        // تقرير الشفت: عدد البلصات واسم الجهاز على سطر إيراد الجلسة وحده،
        // وسطر التحصيل صفر حتى لا تُحسب البلصات مرتين في الإجمالي.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var revenueLine = Assert.Single(report.Lines,
            l => l.Source == "جلسة موظف — إيراد");
        Assert.Equal(350m, revenueLine.MeterUnits);
        Assert.Equal("جهاز جلسات 21", revenueLine.DeviceName);
        var collectionLine = Assert.Single(report.Lines,
            l => l.Source == "جلسة موظف — تحصيل");
        Assert.Equal(0m, collectionLine.MeterUnits);
        Assert.Equal(350m, report.MeterUnitsTotal);

        // المستهلك يشملها مع تمييز مصدرها، قبل الاعتماد.
        var meter = Assert.Single(report.Meters, m => m.AssetId == assetId);
        Assert.Equal(350m, meter.Consumed);
        Assert.Equal(350m, meter.EmployeeSessionUnits);
        Assert.Equal(350m, meter.Closing);

        // إدارة الأجهزة قبل الاعتماد: حركة مسودة مرتبطة بالموظف والشفت،
        // وقيمة العداد الحالية لم تتحدث بعد.
        var draftStatement = await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, DateTime.Today);
        Assert.Equal(350m, Assert.Single(draftStatement.Rows).Consumed);
        var draftMovement = Assert.Single(draftStatement.Movements,
            m => m.Source == "EMPLOYEE_SESSION");
        Assert.True(draftMovement.IsDraft);
        Assert.Equal(350m, draftMovement.Units);
        Assert.Contains("موظف جلسات 21", draftMovement.Note);
        Assert.Equal(0m, await CurrentMeterAsync(assetId));

        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        // اللقطة المجمدة بعد الإغلاق والاعتماد تحمل البلصات وإجماليها كما هي.
        var frozen = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal(350m, Assert.Single(frozen.Lines,
            l => l.Source == "جلسة موظف — إيراد").MeterUnits);
        Assert.Equal(350m, frozen.MeterUnitsTotal);

        // بعد الاعتماد: قراءة مرتبطة بالجلسة وقيمة حالية محدثة في إدارة الأجهزة.
        Assert.Equal(350m, await CurrentMeterAsync(assetId));
        var statement = await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, DateTime.Today);
        Assert.Equal(350m, statement.CurrentValue);
        Assert.Equal(350m, Assert.Single(statement.Rows).Consumed);
        var movement = Assert.Single(statement.Movements,
            m => m.Source == "EMPLOYEE_SESSION");
        Assert.False(movement.IsDraft);
        Assert.Equal(350m, movement.Value);
        Assert.Contains("جلسة موظف", movement.Note);
        Assert.Contains("موظف جلسات 21", movement.Note);

        // تعديل وحدات مرحّلة بعد إعادة الفتح يطبق الفرق فقط، وتغيير الجهاز ينقلها.
        await _db.TreasuryService().ReopenShiftAsync(actor, f.ShiftId, "تعديل عداد");
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id, Field = "meter_units", NewValue = "300"
        });
        Assert.Equal(300m, await CurrentMeterAsync(assetId));
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id, Field = "meter_asset",
            NewValue = secondAssetId.ToString()
        });
        Assert.Equal(0m, await CurrentMeterAsync(assetId));
        Assert.Equal(300m, await CurrentMeterAsync(secondAssetId));

        // الإغلاق والاعتماد ثانية لا يكرر القراءة ولا الوحدات.
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        Assert.Equal(0m, await CurrentMeterAsync(assetId));
        Assert.Equal(300m, await CurrentMeterAsync(secondAssetId));
        await using var check = new NpgsqlConnection(TestDb.AdminConnection);
        await check.OpenAsync();
        Assert.Equal(4, await check.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM asset_meter_readings
            WHERE source = 'EMPLOYEE_SESSION' AND note LIKE '%' || @doc || '%'
            """, new { doc = session.DocNo }));
    }

    [Fact]
    public async Task Metered_session_requires_branch_asset_and_positive_units()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("22");
        var assetId = await CreateMeterAssetAsync("22", f.Branch);
        var otherBranch = await _db.CreateBranchAsync("ES-B-22O", "فرع جهاز آخر");
        var foreignAssetId = await CreateMeterAssetAsync("22O", otherBranch);

        EmployeeSessionInput Input(Guid? asset, decimal units) => new()
        {
            BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = f.ServiceId,
            Quantity = 1, UnitPrice = 200m, MeteredAssetId = asset, MeterUnits = units
        };

        // صنف غير مرتبط بعداد: جهاز أو وحدات مرفوضة، وبدونهما يعمل كما كان.
        var notMetered = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, Input(assetId, 10m)));
        Assert.Equal("validation.item_not_metered", notMetered.Code);
        var plain = await _db.EmployeeSessions().CreateAsync(actor, Input(null, 0m));
        Assert.Null(plain.MeteredAssetId);
        Assert.Equal(0m, plain.MeterUnits);

        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE items SET is_metered = true WHERE id = @id",
                new { id = f.ServiceId });
        }

        var noAsset = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, Input(null, 10m)));
        Assert.Equal("validation.asset_meter_required", noAsset.Code);
        var zeroUnits = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, Input(assetId, 0m)));
        Assert.Equal("validation.meter_units_required", zeroUnits.Code);
        var foreign = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessions().CreateAsync(actor, Input(foreignAssetId, 10m)));
        Assert.Equal("validation.asset_not_metered", foreign.Code);
    }
}
