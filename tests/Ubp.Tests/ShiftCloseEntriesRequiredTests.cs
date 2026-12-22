using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0348: شرط إدخال النقد المعدود وقراءة الجهاز قبل إقفال الشفت المفتوح
/// يدوياً — إعداد لكل فرع افتراضيه مقفول، فحص الخادم داخل معاملة الإقفال،
/// رسالة الرفض تسمّي الناقص، والإقفال الآلي بره الشرط تماماً.
/// </summary>
public sealed class ShiftCloseEntriesRequiredTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftCloseEntriesRequiredTests(TestDb db) => _db = db;

    [Fact]
    public async Task Manual_close_requires_counted_cash_and_meter_reading_when_branch_setting_on()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("CE-B", "فرع شرط الإدخال");

        // الافتراضي مقفول: لا يتغير سلوك أي فرع عند التحديث.
        Assert.False(await ScalarAsync<bool>(
            "SELECT require_counted_cash_and_meter_reading_before_shift_close " +
            "FROM branches WHERE id = @id", new { id = branch }));
        await SqlAsync(
            "UPDATE branches SET require_counted_cash_and_meter_reading_before_shift_close = true " +
            "WHERE id = @id", new { id = branch });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "CE-T", NameAr = "خزينة شرط الإدخال",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);

        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        var retiredMeterId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO asset_categories
                (id, code, name_ar, depreciation_method, useful_life_months, is_metered)
            VALUES (@id, 'CE-AC', 'تصنيف شرط الإدخال', 'LINEAR', 60, true)
            """, new { id = categoryId });
        await SqlAsync("""
            INSERT INTO fixed_assets
                (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered,
                 meter_type, current_meter_value)
            VALUES (@id, 'CE-AS', 'جهاز شرط الإدخال', @category, @branch, current_date, 1000,
                    true, 'UNITS', 0)
            """, new { id = assetId, category = categoryId, branch });
        // جهاز عدّاده ملغي وله قراءة قديمة: يظهر في التقرير ولا يُطلب إدخاله.
        await SqlAsync("""
            INSERT INTO fixed_assets
                (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered,
                 meter_type, current_meter_value)
            VALUES (@id, 'CE-OLD', 'جهاز عدّاد ملغي', @category, @branch, current_date, 1000,
                    false, 'UNITS', 0)
            """, new { id = retiredMeterId, category = categoryId, branch });
        await SqlAsync("""
            INSERT INTO asset_meter_readings (asset_id, value, delta, source, created_by)
            VALUES (@id, 10, 0, 'MANUAL', @user)
            """, new { id = retiredMeterId, user = actor.UserId });

        var treasury = _db.TreasuryService();
        var shift = await treasury.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        // الخليتان فارغتان قبل الإدخال — لا صفر.
        var open = await treasury.GetShiftReportAsync(actor, shift.Id);
        Assert.Null(Assert.Single(open.CashCounts).CountedCash);
        Assert.Null(Assert.Single(open.Meters, m => m.AssetId == assetId).Actual);

        // الإقفال اليدوي بلا إدخال مرفوض ويسمّي الخزينة والجهاز الناقصين.
        var refused = await Assert.ThrowsAsync<ValidationAppException>(
            () => treasury.CloseShiftAsync(actor, shift.Id, counts: []));
        Assert.Equal("validation.shift_close_entries_required", refused.Code);
        Assert.Contains("خزينة شرط الإدخال", refused.Args["missing"]);
        Assert.Contains("جهاز شرط الإدخال", refused.Args["missing"]);
        Assert.DoesNotContain("جهاز عدّاد ملغي", refused.Args["missing"]);

        // إدخال النقد فقط: الرفض يسمّي الجهاز وحده.
        await treasury.SaveCountedCashAsync(actor, shift.Id, treasuryId, 0m);
        var stillRefused = await Assert.ThrowsAsync<ValidationAppException>(
            () => treasury.CloseShiftAsync(actor, shift.Id, counts: []));
        Assert.DoesNotContain("خزينة شرط الإدخال", stillRefused.Args["missing"]);
        Assert.Contains("جهاز شرط الإدخال", stillRefused.Args["missing"]);

        // قراءة صفر مدخلة صراحة تكفي، فيُقفل الشفت يدوياً.
        await treasury.SetMeterReadingAsync(actor, assetId, 0m);
        var closed = await treasury.CloseShiftAsync(actor, shift.Id, counts: []);
        Assert.Equal(ShiftStatuses.Closed, closed.Status);

        // الإقفال الآلي بره الشرط: شفت جديد بلا أي إدخال يُقفل آلياً.
        var next = await treasury.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var autoClosed = await _db.TreasuryRepo.CloseShiftAsync(
            next.Id, null, null, actor.UserId, autoClosed: true);
        Assert.Equal(ShiftStatuses.Closed, autoClosed.Status);
    }

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<T> ScalarAsync<T>(string sql, object parameters)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<T>(sql, parameters);
    }
}
