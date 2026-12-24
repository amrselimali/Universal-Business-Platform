using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// صلاحية جلسات الموظفين المستقلة (0352): صاحبها مع عرض نقطة البيع
/// يسجّل ويحذف بلا إتمام بيع، وصاحب إتمام البيع يبقى يعمل كما كان،
/// وصاحب العرض وحده مرفوض.
/// </summary>
public sealed partial class EmployeeSessionTests
{
    private async Task<ActorContext> PosActorAsync(Fixture f, string suffix,
        params string[] actions)
    {
        var userId = await _db.CreateUserAsync("es-perm-" + suffix, "Test-User!2026",
            new[] { f.Branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "ES-PERM-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in actions)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions
                    (role_id, screen_code, action_code, is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 1)
                """, new { roleId, screen = ScreenCodes.PosTerminal, action });
        return new ActorContext
        {
            UserId = userId, Username = "es-perm-" + suffix,
            IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = f.Branch, AllowedBranchIds = new[] { f.Branch },
            AllBranchIds = new[] { f.Branch }
        };
    }

    private EmployeeSessionInput SessionInput(Fixture f) => new()
    {
        BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = f.ServiceId,
        Quantity = 1, UnitPrice = 200m, DocDate = DateTime.Today,
        CartToken = Guid.CreateVersion7()
    };

    [Fact]
    public async Task Employee_sessions_permission_alone_registers_and_deletes()
    {
        var f = await SetupAsync("41");
        var sessionsOnly = await PosActorAsync(f, "41S",
            ActionCodes.View, ActionCodes.EmployeeSessions);
        var session = await _db.EmployeeSessions()
            .CreateAsync(sessionsOnly, SessionInput(f));
        Assert.True(await _db.EmployeeSessions()
            .DeleteAsync(sessionsOnly, session.Id));

        // إتمام البيع وحده يبقى يعمل كما كان قبل الصلاحية المستقلة.
        var checkoutOnly = await PosActorAsync(f, "41C",
            ActionCodes.View, ActionCodes.Checkout);
        var byCheckout = await _db.EmployeeSessions()
            .CreateAsync(checkoutOnly, SessionInput(f));
        Assert.True(await _db.EmployeeSessions()
            .DeleteAsync(checkoutOnly, byCheckout.Id));

        // العرض وحده لا يسجّل ولا يحذف.
        var viewOnly = await PosActorAsync(f, "41V", ActionCodes.View);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.EmployeeSessions().CreateAsync(viewOnly, SessionInput(f)));
        var adminSession = await CreateSessionAsync(f);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.EmployeeSessions().DeleteAsync(viewOnly, adminSession.Id));
    }
}
