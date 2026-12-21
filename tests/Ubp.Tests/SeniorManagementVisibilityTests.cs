using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حجب موظفي الإدارة العليا — 0326: بلا صلاحية مستقلة يغيب المحجوب من
/// القوائم والبحث وشاشة الموظفون، ويُرفض وصوله المباشر، ويُقنَّع اسمه
/// تاريخياً؛ صاحب الصلاحية والمدير الأعلى يريانه، وهو يرى قسيمته فقط.
/// </summary>
public sealed class SeniorManagementVisibilityTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public SeniorManagementVisibilityTests(TestDb db) => _db = db;

    private SeniorVisibilityGuard Guard() =>
        new(_db.Permissions(), _db.EmployeeRepo, new SeniorVisibilityContext());

    private async Task<(Employee Senior, Employee Normal, Guid Branch)> SeedAsync(string suffix)
    {
        var admin = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("SM-B-" + suffix, "فرع الإدارة العليا " + suffix);
        var senior = await _db.MasterData().SaveEmployeeAsync(admin, null, 0, new EmployeeInput
        {
            NameAr = "مدير محجوب " + suffix, IsServiceExecutor = true,
            IsSeniorManagement = true, BranchId = branch, Phone = "01000000301"
        });
        var normal = await _db.MasterData().SaveEmployeeAsync(admin, null, 0, new EmployeeInput
        {
            NameAr = "موظف عادي " + suffix, IsServiceExecutor = true,
            BranchId = branch, Phone = "01000000302"
        });
        return (senior, normal, branch);
    }

    private async Task<ActorContext> UserWithAsync(string suffix, Guid branch,
        params (string Screen, string Action)[] grants)
    {
        var userId = await _db.CreateUserAsync("sm-user-" + suffix, "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "SM-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var (screen, action) in grants)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new { roleId, screen, action });
        PermissionService.InvalidateAll();
        return new ActorContext
        {
            UserId = userId, Username = "sm-user-" + suffix, Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Without_permission_senior_hidden_from_lists_search_and_direct_access()
    {
        var (senior, normal, branch) = await SeedAsync("1");
        var limited = await UserWithAsync("1", branch,
            (ScreenCodes.Employees, ActionCodes.View),
            (ScreenCodes.Employees, ActionCodes.Edit));

        var page = await _db.MasterData().ListEmployeesAsync(limited,
            new PageRequest { PageSize = 50, Search = "مدير محجوب" }, false);
        Assert.DoesNotContain(page.Items, e => e.Id == senior.Id);
        Assert.Equal(0, page.Total);

        var all = await _db.MasterData().ListEmployeesAsync(limited,
            new PageRequest { PageSize = 50 }, false);
        Assert.Contains(all.Items, e => e.Id == normal.Id);
        Assert.DoesNotContain(all.Items, e => e.Id == senior.Id);

        var options = await _db.MasterData().EmployeeOptionsAsync(limited);
        Assert.DoesNotContain(options, e => e.Id == senior.Id);
        Assert.Contains(options, e => e.Id == normal.Id);

        var branchOptions = await _db.MasterData().EmployeeBranchOptionsAsync(limited, branch);
        Assert.DoesNotContain(branchOptions, e => e.Id == senior.Id);

        // وصول مباشر بالمعرف: تعديل وإيقاف وحذف كأنه غير موجود.
        await Assert.ThrowsAsync<NotFoundAppException>(() =>
            _db.MasterData().SaveEmployeeAsync(limited, senior.Id, senior.Version,
                new EmployeeInput
                {
                    Code = senior.Code, NameAr = senior.NameAr, IsServiceExecutor = true,
                    IsSeniorManagement = true, BranchId = branch
                }));
        await Assert.ThrowsAsync<NotFoundAppException>(() =>
            Guard().EnsureVisibleAsync(limited, senior.Id));
        // الموظف العادي لا يتغير عليه شيء.
        Assert.Equal(normal.Id, (await Guard().EnsureVisibleAsync(limited, normal.Id)).Id);
    }

    [Fact]
    public async Task With_permission_and_super_admin_senior_visible()
    {
        var (senior, _, branch) = await SeedAsync("2");
        var holder = await UserWithAsync("2", branch,
            (ScreenCodes.Employees, ActionCodes.View),
            (ScreenCodes.Employees, ActionCodes.ViewSeniorManagement));

        var page = await _db.MasterData().ListEmployeesAsync(holder,
            new PageRequest { PageSize = 50, Search = "مدير محجوب 2" }, false);
        Assert.Contains(page.Items, e => e.Id == senior.Id);
        Assert.Equal(senior.Id, (await Guard().EnsureVisibleAsync(holder, senior.Id)).Id);

        var admin = await _db.AdminActorAsync();
        var adminPage = await _db.MasterData().ListEmployeesAsync(admin,
            new PageRequest { PageSize = 50, Search = "مدير محجوب 2" }, false);
        Assert.Contains(adminPage.Items, e => e.Id == senior.Id);
    }

    [Fact]
    public async Task Flagging_requires_the_senior_permission()
    {
        var (_, normal, branch) = await SeedAsync("3");
        var editor = await UserWithAsync("3", branch,
            (ScreenCodes.Employees, ActionCodes.View),
            (ScreenCodes.Employees, ActionCodes.Edit),
            (ScreenCodes.Employees, ActionCodes.Create));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.MasterData().SaveEmployeeAsync(editor, normal.Id, normal.Version,
                new EmployeeInput
                {
                    Code = normal.Code, NameAr = normal.NameAr, IsServiceExecutor = true,
                    IsSeniorManagement = true, BranchId = branch
                }));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.MasterData().SaveEmployeeAsync(editor, null, 0, new EmployeeInput
            {
                NameAr = "محجوب جديد", IsServiceExecutor = true,
                IsSeniorManagement = true, BranchId = branch
            }));
        Assert.False((await _db.EmployeeRepo.GetAsync(normal.Id))!.IsSeniorManagement);
    }

    [Fact]
    public async Task Senior_self_sees_only_own_record_via_allow_self()
    {
        var (senior, _, branch) = await SeedAsync("4");
        var selfUserId = await _db.CreateUserAsync("sm-self-4", "Test-User!2026",
            new[] { branch });
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE employees SET user_id = @selfUserId WHERE id = @id",
                new { selfUserId, id = senior.Id });
        var self = new ActorContext
        {
            UserId = selfUserId, Username = "sm-self-4", Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };

        Assert.Equal(senior.Id,
            (await Guard().EnsureVisibleAsync(self, senior.Id, allowSelf: true)).Id);
        await Assert.ThrowsAsync<NotFoundAppException>(() =>
            Guard().EnsureVisibleAsync(self, senior.Id));
    }

    [Fact]
    public void Mask_name_only_for_senior_without_permission()
    {
        Assert.Equal("موظف إدارة عليا",
            SeniorVisibilityGuard.MaskName(false, true, "اسم حقيقي"));
        Assert.Equal("اسم حقيقي",
            SeniorVisibilityGuard.MaskName(true, true, "اسم حقيقي"));
        Assert.Equal("اسم حقيقي",
            SeniorVisibilityGuard.MaskName(false, false, "اسم حقيقي"));
    }
}
