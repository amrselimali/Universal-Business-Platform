using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تجميعات بنود تقارير المرتبات المحفوظة لكل مستخدم (0310): أكثر
/// من عمود تجميع بسجل المرتبات وأكثر من سطر تجميع بالقسيمة،
/// تُحمَّل عند فتح الشاشة وتُحفظ عند كل تعديل للمرات القادمة.
/// البند لا يدخل عمودين — يُرفض برسالة واضحة قبل أي حفظ. عرض
/// فقط: لا حساب مرتبات ولا دورة عمل تتغير.
/// </summary>
public sealed class PayrollReportGroupingService
{
    private readonly IPayrollReportGroupingRepository _groupings;

    public PayrollReportGroupingService(
        IPayrollReportGroupingRepository groupings) =>
        _groupings = groupings;

    public async Task<IReadOnlyList<PayrollReportGrouping>> ListAsync(
        Guid userId, string surface, CancellationToken ct = default)
    {
        EnsureSurface(surface);
        return await _groupings.ListAsync(userId, surface, ct);
    }

    /// <summary>حفظ تجميعات المستخدم للسطح كاملة بعد تنقيتها وفحصها.</summary>
    public async Task<IReadOnlyList<PayrollReportGrouping>> SaveAsync(
        Guid userId, string surface,
        IEnumerable<PayrollReportGrouping>? groups,
        CancellationToken ct = default)
    {
        EnsureSurface(surface);
        var normalized = PayrollReportGroupingRules.Normalize(groups);
        await _groupings.SaveAsync(userId, surface, normalized, ct);
        return normalized;
    }

    private static void EnsureSurface(string surface)
    {
        if (!PayrollReportGroupingSurfaces.IsValid(surface))
            throw new AppException("payroll.reports.group_surface_invalid");
    }
}
