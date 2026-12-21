using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// حارس رؤية موظفي الإدارة العليا المحجوبين — 0326.
/// الصلاحية مستقلة على شاشة الموظفون، والمدير والمدير الأعلى يريانهم دائماً
/// بتجاوز الصلاحيات القائم. تُحسم مرة واحدة في سياق الطلب وتُمرَّر كعلم
/// واحد إلى المستودعات والاستعلامات؛ الافتراضي قبل الحسم هو الإخفاء.
/// </summary>
public sealed class SeniorVisibilityGuard
{
    /// <summary>الاسم المقنّع في السجلات التاريخية لمن بلا صلاحية.</summary>
    public const string MaskedNameAr = "موظف إدارة عليا";
    public const string MaskedNameEn = "Senior management employee";

    private readonly PermissionService _permissions;
    private readonly IEmployeeRepository _employees;
    private readonly SeniorVisibilityContext? _context;

    public SeniorVisibilityGuard(PermissionService permissions, IEmployeeRepository employees,
        SeniorVisibilityContext? context = null)
    {
        _permissions = permissions;
        _employees = employees;
        _context = context;
    }

    /// <summary>يحسم علم الرؤية في سياق الطلب مرة واحدة ويعيده.</summary>
    public async Task<bool> ResolveAsync(ActorContext actor, CancellationToken ct = default)
    {
        if (!actor.SeniorVisibilityResolved)
        {
            actor.CanViewSeniorManagement = actor.IsSuperAdmin || actor.IsAdmin
                || await _permissions.HasAsync(actor, ScreenCodes.Employees,
                    ActionCodes.ViewSeniorManagement, ct);
            actor.SeniorVisibilityResolved = true;
        }
        _context?.Resolve(actor.CanViewSeniorManagement);
        return actor.CanViewSeniorManagement;
    }

    /// <summary>
    /// يرفض الوصول المباشر لموظف محجوب كأنه غير موجود.
    /// الاستثناء الوحيد عند allowSelf: الموظف نفسه بحساب مرتبط بملفه
    /// (لقسيمته هو فقط، لا لأي عملية أخرى).
    /// </summary>
    public async Task<Employee> EnsureVisibleAsync(ActorContext actor, Guid employeeId,
        bool allowSelf = false, CancellationToken ct = default)
    {
        var employee = await _employees.GetAsync(employeeId, ct)
            ?? throw new NotFoundAppException();
        if (!employee.IsSeniorManagement) return employee;
        if (await ResolveAsync(actor, ct)) return employee;
        if (allowSelf && employee.UserId is { } userId && userId == actor.UserId)
            return employee;
        throw new NotFoundAppException();
    }

    /// <summary>تقنيع اسم تاريخي عند العرض دون تعديل البيانات المحفوظة.</summary>
    public static string MaskName(bool canViewSenior, bool isSeniorManagement,
        string? name, bool english = false) =>
        canViewSenior || !isSeniorManagement
            ? name ?? ""
            : english ? MaskedNameEn : MaskedNameAr;
}
