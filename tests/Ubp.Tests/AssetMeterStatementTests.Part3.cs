using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من AssetMeterStatementTests — طريقة تسوية «صيانة الجهاز» (0309).</summary>
public sealed partial class AssetMeterStatementTests
{
    /// <summary>
    /// صيانة الجهاز من شاشة تسوية العداد: بلا موظف وبلا اختيار حساب تُرحَّل افتراضيًا
    /// على الحساب المربوط بحساب إيرادات تسويات عدادات الأجهزة في إعدادات الحسابات
    /// (4920 في الشجرة القياسية) مدينًا، ودائنًا نفس حساب الإيرادات كقيد التسوية.
    /// </summary>
    [Fact]
    public async Task Device_maintenance_adjustment_posts_to_meter_revenue_default_account()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MC-B-30", "فرع صيانة الجهاز");
        var asset = await CreateAssetAsync("MC-30", branch, 2m);

        Assert.Equal(chart["4920"].Id,
            await _db.Assets().MeterMaintenanceDefaultAccountAsync(actor));

        var adjustment = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = 15,
                UnitPrice = 2m, ChargeType = MeterAdjustmentChargeTypes.Maintenance,
                Note = "وحدات صيانة الجهاز"
            });
        Assert.Equal(MeterAdjustmentChargeTypes.Maintenance, adjustment.ChargeType);
        Assert.Null(adjustment.EmployeeId);
        Assert.Equal(chart["4920"].Id, adjustment.AccountId);
        Assert.Equal(30m, adjustment.TotalAmount);
        Assert.Equal("posted", adjustment.EntryStatus);
        Assert.NotNull(adjustment.JournalEntryId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var lines = (await connection.QueryAsync<(Guid AccountId, decimal Debit,
            decimal Credit)>(
            "SELECT account_id, debit, credit FROM journal_entry_lines " +
            "WHERE entry_id = @id ORDER BY line_no",
            new { id = adjustment.JournalEntryId })).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(chart["4920"].Id, lines[0].AccountId);
        Assert.Equal(30m, lines[0].Debit);
        Assert.Equal(chart["4920"].Id, lines[1].AccountId);
        Assert.Equal(30m, lines[1].Credit);
        Assert.Equal("MAINTENANCE", await connection.ExecuteScalarAsync<string>(
            "SELECT charge_type FROM asset_meter_adjustments WHERE id = @id",
            new { id = adjustment.Id }));
    }

    /// <summary>
    /// صيانة الجهاز في زر تسوية فرق الشفت: سطر بلا موظف بجانب سطر موظف، قيده مسودة
    /// على الشفت مدين حساب إيرادات تسويات العدادات، وإعادة الحفظ بلا سطر الصيانة
    /// تحذف تسويته المسودة وقيدها دون مساس بسطر الموظف.
    /// </summary>
    [Fact]
    public async Task Shift_difference_can_be_settled_as_device_maintenance()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MC-B-31", "فرع صيانة فرق الشفت");
        var asset = await CreateAssetAsync("MC-31", branch, 2m);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "MC-E-31", NameAr = "موظف فرق صيانة", BranchId = branch,
            TreatmentAccountId = chart["5200"].Id
        }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        var results = await _db.Assets().SaveShiftAllocationsAsync(actor,
            new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = 10,
                Note = $"{asset.Code} — {asset.NameAr}",
                Allocations =
                {
                    new ShiftMeterAllocation { EmployeeId = employeeId, Units = 6 },
                    new ShiftMeterAllocation
                    {
                        ChargeType = MeterAdjustmentChargeTypes.Maintenance, Units = 4
                    }
                }
            });
        Assert.Equal(2, results.Count);
        var maintenance = Assert.Single(results, r =>
            r.ChargeType == MeterAdjustmentChargeTypes.Maintenance);
        Assert.Null(maintenance.EmployeeId);
        Assert.Equal(chart["4920"].Id, maintenance.AccountId);
        Assert.Equal(8m, maintenance.TotalAmount);
        Assert.Equal("draft", maintenance.EntryStatus);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(chart["4920"].Id, await connection.ExecuteScalarAsync<Guid>(
            "SELECT account_id FROM journal_entry_lines WHERE entry_id = @id AND line_no = 1",
            new { id = maintenance.JournalEntryId }));
        Assert.Equal(shift.Id, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT shift_id FROM journal_entries WHERE id = @id",
            new { id = maintenance.JournalEntryId }));

        // سطرا صيانة في توزيع واحد مرفوضان.
        var duplicate = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().SaveShiftAllocationsAsync(actor, new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = 10,
                Allocations =
                {
                    new ShiftMeterAllocation
                    {
                        ChargeType = MeterAdjustmentChargeTypes.Maintenance, Units = 3
                    },
                    new ShiftMeterAllocation
                    {
                        ChargeType = MeterAdjustmentChargeTypes.Maintenance, Units = 2
                    }
                }
            }));
        Assert.Equal("validation.meter_allocation_duplicate", duplicate.Code);

        // إعادة الحفظ بسطر الموظف فقط: تُحذف تسوية الصيانة المسودة وقيدها.
        var kept = await _db.Assets().SaveShiftAllocationsAsync(actor,
            new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = 10,
                Allocations = { new ShiftMeterAllocation { EmployeeId = employeeId, Units = 6 } }
            });
        Assert.Single(kept);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM asset_meter_adjustments WHERE shift_id = @id",
            new { id = shift.Id }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM journal_entries WHERE id = @id",
            new { id = maintenance.JournalEntryId }));
    }
}
