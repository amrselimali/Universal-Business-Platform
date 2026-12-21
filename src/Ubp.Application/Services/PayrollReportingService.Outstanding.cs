using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// جزء تقرير القروض والجزاءات المستحقة من PayrollReportingService:
/// قراءة فقط بنطاق فروع المستخدم (المشرف العام يرى الكل)، بفلاتر
/// الفرع والموظف ونوع البند والحالة، وإجماليات وتصدير CSV من
/// الصفوف المعروضة نفسها.
/// </summary>
public sealed partial class PayrollReportingService
{
    /// <summary>
    /// تقرير المستحقات كما في تاريخ اليوم (أو تاريخ معطى للاختبار):
    /// الافتراضي المستحق والمتأخر فقط؛ المسدد والملغي وقيد الاعتماد
    /// لا تظهر إلا باختيار حالة تشملها صراحة في الفلتر.
    /// </summary>
    public async Task<PayrollOutstandingReport> OutstandingDeductionsAsync(
        ActorContext actor, PayrollOutstandingFilter filter,
        DateOnly? asOf = null, CancellationToken ct = default)
    {
        await ResolveSeniorAsync(actor, ct);
        var day = asOf ?? DateOnly.FromDateTime(DateTime.Today);
        var rows = await _reports.OutstandingDeductionsAsync(
            filter.BranchId, filter.EmployeeId, day, ct);
        // نطاق الفروع: فرع خارج نطاق المستخدم لا تظهر سطوره ولو طُلب
        // صراحة في الفلتر — على نمط تدقيق المرتبات.
        if (!actor.IsSuperAdmin)
            rows = rows.Where(r => actor.CanAccessBranch(r.BranchId)).ToList();
        return PayrollOutstandingReport.Build(rows, filter, day);
    }
}
