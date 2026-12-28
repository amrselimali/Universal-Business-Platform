using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed class AuditQueryService
{
    private readonly PermissionService _permissions;
    private readonly Infrastructure.Repositories.IAuditRepository _repository;
    private readonly Infrastructure.Repositories.IUserRepository _users;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly Infrastructure.Repositories.IEmployeeRepository? _employees;

    public AuditQueryService(PermissionService permissions,
        Infrastructure.Repositories.IAuditRepository repository,
        Infrastructure.Repositories.IUserRepository users,
        SeniorVisibilityGuard? seniorGuard = null,
        Infrastructure.Repositories.IEmployeeRepository? employees = null)
    {
        _permissions = permissions; _repository = repository; _users = users;
        _seniorGuard = seniorGuard; _employees = employees;
    }

    public async Task<KeysetPage<AuditEntry>> ListAsync(ActorContext actor, AuditFilter filter,
        CancellationToken ct = default)
    {
        var scope = await _permissions.GetScopeAsync(actor, ScreenCodes.AuditLog, ActionCodes.View, ct);
        if (scope < 0) throw new ForbiddenException();
        var page = await _repository.ListAsync(filter, scope, actor.UserId, actor.AllowedBranchIds,
            actor.IsAdmin, 25, ct);
        // حجب الإدارة العليا — 0326: صفوف ملف المحجوب تُحذف من العرض،
        // وأسماؤهم تُقنَّع في أي حمولة تاريخية أخرى؛ المبالغ تبقى.
        var canView = _seniorGuard is null
            ? actor.CanViewSeniorManagement
            : await _seniorGuard.ResolveAsync(actor, ct);
        if (canView || _employees is null) return page;
        var seniors = await _employees.ListSeniorManagementAsync(ct);
        if (seniors.Count == 0) return page;
        var seniorIds = seniors.Select(e => e.Id.ToString()).ToHashSet(
            StringComparer.OrdinalIgnoreCase);
        // الاسم المشترك مع غير محجوب لا يُستبدل في الحمولة النصية
        // حتى لا يُقنَّع غير المحجوب؛ حذف صفوف ملف المحجوب بمعرفه كما هو.
        var shared = (await _employees.ListNonSeniorManagementAsync(ct))
            .SelectMany(e => new[] { e.NameAr, e.NameEn })
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!).ToHashSet(StringComparer.Ordinal);
        var names = seniors
            .SelectMany(e => new[] { e.NameAr, e.NameEn })
            .Where(n => !string.IsNullOrWhiteSpace(n) && n!.Length > 2
                        && !shared.Contains(n!))
            .Select(n => n!).Distinct().OrderByDescending(n => n.Length).ToList();
        string? Scrub(string? json)
        {
            if (string.IsNullOrEmpty(json)) return json;
            foreach (var name in names)
                json = json.Replace(name, SeniorVisibilityGuard.MaskedNameAr,
                    StringComparison.Ordinal);
            return json;
        }
        var items = page.Items
            .Where(e => !(e.TableName.Equals("employees", StringComparison.OrdinalIgnoreCase)
                          && seniorIds.Contains(e.RecordId)))
            .Select(e =>
            {
                e.OldData = Scrub(e.OldData);
                e.NewData = Scrub(e.NewData);
                return e;
            }).ToList();
        return new KeysetPage<AuditEntry>
        {
            Items = items, NextBeforeId = page.NextBeforeId,
            HasMore = page.HasMore, PageSize = page.PageSize
        };
    }

    /// <summary>كل المستخدمين (حتى غير النشطين) لفلتر السجل — لا أول 25 فقط.</summary>
    public async Task<IReadOnlyList<UserListItem>> GetFilterUsersAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        var scope = await _permissions.GetScopeAsync(actor, ScreenCodes.AuditLog, ActionCodes.View, ct);
        if (scope < 0) throw new ForbiddenException();
        var all = new List<UserListItem>();
        for (var page = 1; ; page++)
        {
            var result = await _users.ListAsync(
                new PageRequest { Page = page, PageSize = 25, IncludeInactive = true },
                scope, actor.UserId, actor.AllowedBranchIds, actor.IsAdmin,
                actor.IsSuperAdmin, ct);
            all.AddRange(result.Items);
            if (all.Count >= result.Total || result.Items.Count == 0) break;
        }
        return all;
    }

    /// <summary>
    /// جداول فلتر السجل: كل جداول التشغيل المعروفة، مضافاً إليها أي جدول
    /// موجود فعلاً في السجل — شامل لكل حركة بالتطبيق.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetFilterTablesAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        var scope = await _permissions.GetScopeAsync(actor, ScreenCodes.AuditLog, ActionCodes.View, ct);
        if (scope < 0) throw new ForbiddenException();
        var present = await _repository.ListTablesAsync(scope, actor.UserId,
            actor.AllowedBranchIds, actor.IsAdmin, ct);
        return AuditLabels.KnownTables.Union(present, StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => AuditLabels.Table(t, "ar"), StringComparer.Ordinal).ToList();
    }
}
