using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// صلاحية «ملحق جلسة» المستقلة — 0374: لا تُمنح لأي دور تلقائيًا،
/// وتتحكم في ظهور الزر (Can على شاشة الخدمات المحجوزة) وفي الحفظ خادميًا،
/// وحاملها مع عرض الخدمات المحجوزة وحده يسجل بسداده، ولا تفتح شاشات أخرى.
/// </summary>
public sealed partial class SessionSupplementTests
{
    private async Task<ActorContext> SupplementActorAsync(Guid branch, string suffix,
        params (string Screen, string Action)[] grants)
    {
        var userId = await _db.CreateUserAsync("ss-perm-" + suffix, "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "SS-PERM-R-" + suffix });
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
            UserId = userId, Username = "ss-perm-" + suffix,
            IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }
        };
    }

    [Fact]
    public async Task Supplement_permission_is_independent_and_not_granted_by_default()
    {
        var admin = await _db.AdminActorAsync();
        var f = await SetupAsync("PERM");
        await _db.TreasuryService().OpenShiftAsync(admin,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var originalLineId = await ExecuteOneAsync(f);

        // مسجلة على شاشة الخدمات المحجوزة وحدها.
        var screens = AppRegistry.Screens
            .Where(s => s.Actions.Any(a => a.Code == ActionCodes.SessionSupplement))
            .Select(s => s.Code).ToList();
        Assert.Equal(new[] { ScreenCodes.Reservations }, screens);

        // عرض الخدمات المحجوزة وحده: الزر لا يظهر (لا صلاحية) والحفظ مرفوض،
        // وتصحيح السعر لا يفتح الملحق.
        var viewOnly = await SupplementActorAsync(f.Branch, "V",
            (ScreenCodes.Reservations, ActionCodes.View),
            (ScreenCodes.Reservations, ActionCodes.AdjustPrice));
        Assert.False(await _db.Permissions().HasAsync(viewOnly,
            ScreenCodes.Reservations, ActionCodes.SessionSupplement));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.BookingService().CreateSessionSupplementAsync(viewOnly,
                Input(f, originalLineId)));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.BookingService().ListSupplementSessionsAsync(viewOnly, f.Branch, f.LineId));

        // حاملها مع العرض وحده يسجل بسداده، ولا تفتح له شاشات أخرى.
        var holder = await SupplementActorAsync(f.Branch, "H",
            (ScreenCodes.Reservations, ActionCodes.View),
            (ScreenCodes.Reservations, ActionCodes.SessionSupplement));
        Assert.True(await _db.Permissions().HasAsync(holder,
            ScreenCodes.Reservations, ActionCodes.SessionSupplement));
        var result = await _db.BookingService().CreateSessionSupplementAsync(holder,
            Input(f, originalLineId));
        Assert.Equal(50, result.Amount);
        Assert.NotNull(result.VoucherId);
        var visible = await _db.Permissions().GetVisibleScreenCodesAsync(holder);
        Assert.Contains(ScreenCodes.Reservations, visible);
        Assert.DoesNotContain(ScreenCodes.PosTerminal, visible);
        Assert.DoesNotContain(ScreenCodes.TreasuryShifts, visible);
        Assert.False(await _db.Permissions().HasAsync(holder,
            ScreenCodes.Reservations, ActionCodes.AdjustPrice));

        // لا دور مزروع يحملها: منحها يدوي فقط من شاشة الأدوار.
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM role_permissions
            WHERE action_code = 'SESSION_SUPPLEMENT' AND is_allowed
            """));
    }
}
