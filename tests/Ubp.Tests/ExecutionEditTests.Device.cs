using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تعديل جهاز الليزر/العداد لجلسة عميل (خدمة محجوزة منفذة) من «تعديل بيانات
/// الشفت» بنفس مسار تعديل البلصات: العكسي على الجهاز القديم والمعدّل على
/// الجديد، فينتقل المستهلك وقراءة العداد دون تغيير البلصات أو عمولة المرتبات.
/// </summary>
public sealed partial class ExecutionEditTests
{
    private sealed record DeviceFixture(
        ActorContext Actor, Guid Branch, Guid ItemId, Guid EmployeeId,
        Guid WrongAsset, Guid CorrectAsset, Guid UnlinkedAsset, Guid ForeignAsset,
        Guid ExecutionId, Guid ExecutionLineId, Guid ShiftId, Guid OpenShiftId);

    /// <summary>تنفيذ مرحّل 3 بلصات على الجهاز الخاطئ ثم شفت مفتوح للتعديل منه.</summary>
    private async Task<DeviceFixture> SetupDeviceAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CustomerReceivable,
            chart["1110"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync($"EE-DB-{suffix}", "فرع تعديل الجهاز");
        var otherBranch = await _db.CreateBranchAsync($"EE-DBX-{suffix}", "فرع جهاز آخر");
        var warehouse = await _db.CreateWarehouseAsync($"EE-DW-{suffix}", "مخزن تعديل الجهاز",
            branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = $"EE-DU-{suffix}", NameAr = "وحدة تعديل الجهاز" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = $"EE-DSV-{suffix}", NameAr = "خدمة تعديل الجهاز", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var categoryId = Guid.CreateVersion7();
        var wrong = Guid.CreateVersion7();
        var correct = Guid.CreateVersion7();
        var unlinked = Guid.CreateVersion7();
        var foreign = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO asset_categories
                    (id, code, name_ar, depreciation_method, useful_life_months, is_metered)
                VALUES (@id, @code, 'تصنيف أجهزة ليزر', 'LINEAR', 60, true)
                """, new { id = categoryId, code = $"EE-DAC-{suffix}" });
            foreach (var (id, code, name, assetBranch) in new[]
                     {
                         (wrong, $"EE-DAW-{suffix}", "جهاز خاطئ", branch),
                         (correct, $"EE-DAC2-{suffix}", "جهاز صحيح", branch),
                         (unlinked, $"EE-DAU-{suffix}", "جهاز غير مربوط", branch),
                         (foreign, $"EE-DAF-{suffix}", "جهاز فرع آخر", otherBranch)
                     })
                await c.ExecuteAsync("""
                    INSERT INTO fixed_assets
                        (id, code, name_ar, category_id, branch_id, purchase_date, cost,
                         is_metered, meter_type, current_meter_value)
                    VALUES (@id, @code, @name, @category, @branch, current_date, 1000,
                            true, 'UNITS', 0)
                    """, new { id, code, name, category = categoryId, branch = assetBranch });
            await c.ExecuteAsync("UPDATE items SET is_metered = true WHERE id = @id",
                new { id = service.Id });
        }
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = $"EE-DC-{suffix}", NameAr = "عميل تعديل الجهاز" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = $"EE-DE-{suffix}", NameAr = "موظف تعديل الجهاز", IsServiceExecutor = true },
            actor.UserId);
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId,
            Lines = { new BookingLineInput { ItemId = service.Id, UnitId = service.BaseUnitId,
                WarehouseId = warehouse, Quantity = 1, UnitPrice = 100 } }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);
        var line = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single();
        // التنفيذ على الجهاز الخاطئ بـ3 بلصات داخل شفت يُغلق ويُعتمد،
        // ثم يُفتح شفت جديد ويُعدَّل الجهاز من الشفت المعتمد نفسه.
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var execution = await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        {
            BookingLineId = line.Id, Quantity = 1, EmployeeId = employeeId,
            MeteredAssetId = wrong, MeterUnits = 3
        });
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        var openShift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var executionLineId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT id FROM booking_execution_lines WHERE execution_id = @id",
            new { id = execution.ExecutionId });
        return new DeviceFixture(actor, branch, service.Id, employeeId, wrong, correct,
            unlinked, foreign, execution.ExecutionId, executionLineId, shift.Id, openShift.Id);
    }

    private Task EditDeviceAsync(DeviceFixture f, Guid asset) =>
        _db.ShiftEdit().ApplyAsync(f.Actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "booking_execution", DocId = f.ExecutionId,
            LineId = f.ExecutionLineId, Field = "meter_asset", NewValue = asset.ToString()
        });

    [Fact]
    public async Task Wrong_device_moves_consumption_without_changing_pulses_or_payroll()
    {
        var f = await SetupDeviceAsync("1");
        var ops = new PayrollOperationsRepository(_db.Factory);
        var from = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        var to = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
        Assert.Equal(3m, await ops.MeterUnitsTotalAsync(f.EmployeeId, from, to));

        // حقل الجهاز قابل للتعديل في سطر التنفيذ من تعديل بيانات الشفت.
        var editable = Assert.Single((await _db.ShiftEdit().ListAsync(f.Actor, f.ShiftId))
            .Where(l => l.EntityType == "booking_execution"));
        Assert.Contains("meter_asset", editable.Fields);
        Assert.Equal(f.WrongAsset, editable.MeteredAssetId);

        await EditDeviceAsync(f, f.CorrectAsset);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync<(string Type, Guid? Asset, decimal Units,
            string Status)>("""
            SELECT e.execution_type, el.metered_asset_id, el.meter_units, e.status
            FROM booking_executions e JOIN booking_execution_lines el ON el.execution_id = e.id
            WHERE e.parent_execution_id = @id ORDER BY e.execution_type
            """, new { id = f.ExecutionId })).ToList();
        // العكسي على القديم والمعدّل على الجديد، والبلصات ثابتة 3.
        Assert.Contains(rows, x => x.Type == ExecutionTypes.Reversal &&
                                   x.Asset == f.WrongAsset && x.Units == -3m);
        Assert.Contains(rows, x => x.Type == ExecutionTypes.Adjusted &&
                                   x.Asset == f.CorrectAsset && x.Units == 3m &&
                                   x.Status == ExecutionStatuses.Draft);

        // لقطة الشفت المعتمد لا تُمسّ: مستهلكها باقٍ على الجهاز الخاطئ،
        // وفرق الجهاز يظهر في الشفت المفتوح الحالي.
        var approved = await _db.TreasuryService().GetShiftReportAsync(f.Actor, f.ShiftId);
        Assert.Equal(3m, approved.Meters.Single(m => m.AssetId == f.WrongAsset).Consumed);
        var report = await _db.TreasuryService().GetShiftReportAsync(f.Actor, f.OpenShiftId);
        Assert.Equal(-3m, report.Meters.Single(m => m.AssetId == f.WrongAsset).Consumed);
        Assert.Equal(3m, report.Meters.Single(m => m.AssetId == f.CorrectAsset).Consumed);
        Assert.Equal(0m, report.MeterUnitsTotal);

        await _db.TreasuryService().CloseShiftAsync(f.Actor, f.OpenShiftId);
        await _db.TreasuryService().ReviewShiftAsync(f.Actor, f.OpenShiftId);
        // قراءتا العدادين تصححتا عند الترحيل، وعمولة البلصات لم تتغير.
        Assert.Equal(0m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT current_meter_value FROM fixed_assets WHERE id = @id",
            new { id = f.WrongAsset }));
        Assert.Equal(3m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT current_meter_value FROM fixed_assets WHERE id = @id",
            new { id = f.CorrectAsset }));
        Assert.Equal(3m, await ops.MeterUnitsTotalAsync(f.EmployeeId, from, to));
    }

    [Fact]
    public async Task Changing_device_and_pulses_together_lands_on_the_new_device()
    {
        var f = await SetupDeviceAsync("2");
        await EditDeviceAsync(f, f.CorrectAsset);
        // الحقل التالي يوجَّه للمعدّل المسودة كما يفعل الحوار (جهاز ثم بلصات).
        await _db.ShiftEdit().ApplyAsync(f.Actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "booking_execution", DocId = f.ExecutionId,
            LineId = f.ExecutionLineId, Field = "meter_units", NewValue = "5"
        });

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync<(string Type, Guid? Asset, decimal Units)>("""
            SELECT e.execution_type, el.metered_asset_id, el.meter_units
            FROM booking_executions e JOIN booking_execution_lines el ON el.execution_id = e.id
            WHERE e.parent_execution_id = @id ORDER BY e.execution_type
            """, new { id = f.ExecutionId })).ToList();
        Assert.Contains(rows, x => x.Type == ExecutionTypes.Reversal &&
                                   x.Asset == f.WrongAsset && x.Units == -3m);
        Assert.Contains(rows, x => x.Type == ExecutionTypes.Adjusted &&
                                   x.Asset == f.CorrectAsset && x.Units == 5m);

        await _db.TreasuryService().CloseShiftAsync(f.Actor, f.OpenShiftId);
        await _db.TreasuryService().ReviewShiftAsync(f.Actor, f.OpenShiftId);
        Assert.Equal(0m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT current_meter_value FROM fixed_assets WHERE id = @id",
            new { id = f.WrongAsset }));
        Assert.Equal(5m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT current_meter_value FROM fixed_assets WHERE id = @id",
            new { id = f.CorrectAsset }));
    }

    [Fact]
    public async Task Foreign_branch_and_unlinked_devices_are_rejected()
    {
        var f = await SetupDeviceAsync("3");
        // جهاز فرع آخر يُرفض ولو الصنف غير مربوط بجهاز محدد.
        var foreign = await Assert.ThrowsAsync<ValidationAppException>(
            () => EditDeviceAsync(f, f.ForeignAsset));
        Assert.Equal("validation.asset_not_metered", foreign.Code);

        // ربط الصنف بالجهاز الصحيح: جهاز الفرع نفسه غير المربوط يُرفض.
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("UPDATE items SET metered_asset_id = @asset WHERE id = @id",
                new { asset = f.CorrectAsset, id = f.ItemId });
        }
        var unlinked = await Assert.ThrowsAsync<ValidationAppException>(
            () => EditDeviceAsync(f, f.UnlinkedAsset));
        Assert.Equal("validation.asset_not_metered", unlinked.Code);

        // والمربوط نفسه يُقبل، فالرفضان لم يتركا أثراً جزئياً.
        await EditDeviceAsync(f, f.CorrectAsset);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(2, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM booking_executions WHERE parent_execution_id = @id",
            new { id = f.ExecutionId }));
    }
}
