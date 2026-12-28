using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// مساعدات حجب الإدارة العليا لخدمات المرتبات (0326): رفض الوصول
/// المباشر لموظف محجوب كغير موجود، وحسم علم الرؤية في سياق الطلب.
/// الحارس/المستودع اختياريان في منشئات الخدمات (الاختبارات تبنيها
/// مباشرة)؛ عند غيابهما معاً لا يُفرض شيء، وحقن DI يمرّرهما دائماً.
/// </summary>
internal static class PayrollSeniorVisibility
{
    /// <summary>يحسم علم الرؤية للفاعل ويثبّته في سياق الطلب إن وُجد.</summary>
    public static async Task<bool> ResolveAsync(SeniorVisibilityGuard? guard,
        SeniorVisibilityContext? context, ActorContext? actor, CancellationToken ct)
    {
        if (actor is null) return context?.CanViewSeniorManagement ?? false;
        var canView = guard is not null
            ? await guard.ResolveAsync(actor, ct)
            : actor.CanViewSeniorManagement;
        context?.Resolve(canView);
        return canView;
    }

    /// <summary>
    /// يرفض عملية مباشرة على موظف محجوب كأنه غير موجود. موظف غير
    /// موجود أصلاً يُترك لتحقق الخدمة القائم (رسالته المعتادة).
    /// </summary>
    public static async Task EnsureNotHiddenAsync(SeniorVisibilityGuard? guard,
        IEmployeeRepository? employees, ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (employees is not null)
        {
            var employee = await employees.GetAsync(employeeId, ct);
            if (employee is null || !employee.IsSeniorManagement) return;
            if (await ResolveAsync(guard, null, actor, ct)) return;
            throw new NotFoundAppException();
        }
        if (guard is not null)
            await guard.EnsureVisibleAsync(actor, employeeId, allowSelf: false, ct);
    }

    /// <summary>
    /// أسماء غير المحجوبين (عربي/إنجليزي) — الاسم المشترك منها مع
    /// محجوب يُستثنى من تقنيع النص الحر حتى لا يُقنَّع غير المحجوب.
    /// </summary>
    public static async Task<IReadOnlyCollection<string>> SharedNamesAsync(
        IEmployeeRepository? employees, CancellationToken ct)
    {
        if (employees is null) return Array.Empty<string>();
        return (await employees.ListNonSeniorManagementAsync(ct))
            .SelectMany(e => new[] { e.NameAr, e.NameEn })
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>معرّفات المحجوبين عن العارض — فارغة لمن يراهم أو بلا مستودع.</summary>
    public static async Task<IReadOnlySet<Guid>> HiddenIdsAsync(
        IEmployeeRepository? employees, bool canView, CancellationToken ct)
    {
        if (canView || employees is null) return new HashSet<Guid>();
        return (await employees.ListSeniorManagementAsync(ct))
            .Select(e => e.Id).ToHashSet();
    }
}
