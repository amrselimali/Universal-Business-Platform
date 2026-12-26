using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>جزء تقرير الإيرادات من PayrollReportingService.</summary>
public sealed partial class PayrollReportingService
{
    /// <summary>
    /// تقرير الإيرادات: إيراد تنفيذ كل موظف في الفترة موزعاً على
    /// تصنيفات الأصناف، بنفس أساس إيراد محرك العمولات المضبوط من
    /// الشاشة، وسطر الإيراد النقدي أسفل الإجمالي هو إجمالي تحصيلات
    /// الفترة من مزوّد تحصيل الفرع نفسه المستخدم في نسبة الإدارة،
    /// وبقرار 2026-12-26 هو بنفس منطق «تحصيلات الشفتات» حرفيًا
    /// (شفتات مفتوحة داخل الفترة، إيصالات نوافذها وسند تسوية العميلة
    /// بالسالب وجلسات الموظفين المرتبطة) — بلا نسخ منطق.
    /// </summary>
    public async Task<PayrollRevenueReport> RevenueAsync(Guid? branchId,
        string? branchName, DateOnly from, DateOnly to,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var basis = _commissions is null
            ? PayrollCommissionRevenueBases.Net
            : (await _commissions.GetSettingsAsync(ct)).RevenueBasis;
        var cells = await _reports.RevenueCellsAsync(branchId, from, to, basis, ct);
        var cash = 0m;
        var provider = _providers?.FirstOrDefault(p =>
            string.Equals(p.Code, PayrollProviderCatalog.BranchCollection.Code,
                StringComparison.OrdinalIgnoreCase));
        if (provider is not null && branchId is not null)
        {
            cash = await provider.ReadAsync(new PayrollProviderQuery(
                Guid.Empty, branchId, from, to,
                new PayrollDataSource
                {
                    ProviderCode = PayrollProviderCatalog.BranchCollection.Code
                }), ct);
        }
        return PayrollRevenueReport.Build(branchId, branchName, from, to,
            basis, cells, cash);
    }

    /// <summary>
    /// تفصيل خلية موظف × تصنيف في تقرير الإيرادات: سطور المصدر
    /// المكونة للرقم من نفس تعريف مصادر التقرير وبنفس أساس الإيراد،
    /// فمجموعها يطابق الخلية. الموظف الفارغ «سيلفى» والتصنيف الفارغ
    /// «بدون تصنيف».
    /// </summary>
    public async Task<IReadOnlyList<PayrollRevenueDetailLine>> RevenueDetailAsync(
        Guid? branchId, DateOnly from, DateOnly to,
        Guid? employeeId, Guid? categoryId, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        await ResolveSeniorAsync(actor, ct);
        var basis = _commissions is null
            ? PayrollCommissionRevenueBases.Net
            : (await _commissions.GetSettingsAsync(ct)).RevenueBasis;
        return await _reports.RevenueDetailAsync(branchId, from, to, basis,
            employeeId, categoryId, ct);
    }
}
