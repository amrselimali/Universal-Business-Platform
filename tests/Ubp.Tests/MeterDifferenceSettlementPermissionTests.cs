using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// صلاحية «تسوية فرق عدّاد الجهاز» المستقلة (0355): صاحبها مع عرض الشفتات
/// يسجّل التسوية من تقرير الشفت بلا إدارة أصول وبلا تعديل شفت، وزر التسوية
/// لا يظهر لصاحب العرض وحده، والصلاحيتان القائمتان تبقيان تعملان.
/// </summary>
public sealed partial class AssetMeterStatementTests
{
    private async Task<ActorContext> MeterActorAsync(Guid branch, string suffix,
        params (string Screen, string Action)[] grants)
    {
        var userId = await _db.CreateUserAsync("mds-perm-" + suffix, "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "MDS-PERM-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var (screen, action) in grants)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions
                    (role_id, screen_code, action_code, is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 1)
                """, new { roleId, screen, action });
        return new ActorContext
        {
            UserId = userId, Username = "mds-perm-" + suffix,
            IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }
        };
    }

    [Fact]
    public async Task Meter_difference_settlement_permission_is_independent()
    {
        var admin = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MC-B-55", "فرع صلاحية تسوية العدّاد");
        var asset = await CreateAssetAsync("MC-55", branch, 2m);
        var shift = await _db.TreasuryService().OpenShiftAsync(admin,
            new ShiftInput { NormalShift = true, BranchId = branch });

        ShiftMeterAllocationInput Input(decimal units) => new()
        {
            ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
            AdjustedAt = DateTime.Today, Difference = 10,
            Note = $"{asset.Code} — {asset.NameAr}",
            Allocations =
            {
                new ShiftMeterAllocation
                {
                    ChargeType = MeterAdjustmentChargeTypes.Maintenance, Units = units
                }
            }
        };

        // الصلاحية المستقلة مع عرض الشفتات فقط: يحفظ، ويرى الزر،
        // ولا تظهر له إدارة الأصول ولا يملك تعديل الشفت.
        var settleOnly = await MeterActorAsync(branch, "55S",
            (ScreenCodes.TreasuryShifts, ActionCodes.View),
            (ScreenCodes.TreasuryShifts, ActionCodes.MeterDifferenceSettlement));
        var saved = await _db.Assets().SaveShiftAllocationsAsync(settleOnly, Input(5));
        Assert.Single(saved);
        var settleReport = await _db.TreasuryService()
            .GetShiftReportAsync(settleOnly, shift.Id);
        Assert.True(settleReport.CanSettleMeterDifference);
        var visible = await _db.Permissions().GetVisibleScreenCodesAsync(settleOnly);
        Assert.Contains(ScreenCodes.TreasuryShifts, visible);
        Assert.DoesNotContain(ScreenCodes.Assets, visible);
        Assert.False(await _db.Permissions().HasAsync(settleOnly,
            ScreenCodes.TreasuryShifts, ActionCodes.Edit));

        // عرض الشفتات وحده: لا زر ولا حفظ.
        var viewOnly = await MeterActorAsync(branch, "55V",
            (ScreenCodes.TreasuryShifts, ActionCodes.View));
        var viewReport = await _db.TreasuryService()
            .GetShiftReportAsync(viewOnly, shift.Id);
        Assert.False(viewReport.CanSettleMeterDifference);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.Assets().SaveShiftAllocationsAsync(viewOnly, Input(5)));

        // الصلاحيتان القائمتان تبقيان تعملان كما كانتا.
        var shiftEditor = await MeterActorAsync(branch, "55E",
            (ScreenCodes.TreasuryShifts, ActionCodes.View),
            (ScreenCodes.TreasuryShifts, ActionCodes.Edit));
        Assert.Single(await _db.Assets()
            .SaveShiftAllocationsAsync(shiftEditor, Input(6)));
        Assert.True((await _db.TreasuryService()
            .GetShiftReportAsync(shiftEditor, shift.Id)).CanSettleMeterDifference);

        var meterReader = await MeterActorAsync(branch, "55A",
            (ScreenCodes.TreasuryShifts, ActionCodes.View),
            (ScreenCodes.Assets, ActionCodes.AddMeterReading));
        Assert.Single(await _db.Assets()
            .SaveShiftAllocationsAsync(meterReader, Input(7)));
        Assert.True((await _db.TreasuryService()
            .GetShiftReportAsync(meterReader, shift.Id)).CanSettleMeterDifference);
    }
}
