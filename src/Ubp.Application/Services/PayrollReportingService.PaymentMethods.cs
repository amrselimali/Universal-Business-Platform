using Ubp.Core.Results;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// جزء تقرير تجميع المرتبات حسب طريقة السداد من PayrollReportingService (0309):
/// قراءة فقط بنطاق فروع المستخدم، وإجماليات، وتصدير CSV من الصفوف المعروضة نفسها.
/// لا يعرض أي بيانات موظف.
/// </summary>
public sealed partial class PayrollReportingService
{
    public async Task<PayrollPaymentMethodReport> PaymentMethodSummaryAsync(ActorContext actor,
        Guid? branchId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await ResolveSeniorAsync(actor, ct);
        if (from > to) throw new ValidationAppException("validation.date_range_invalid");
        if (!actor.IsSuperAdmin && branchId is { } branch && !actor.CanAccessBranch(branch))
            throw new ForbiddenException();
        var rows = await _reports.PaymentMethodSummaryAsync(branchId, from, to, ct);
        // نطاق الفروع: أي فرع خارج نطاق المستخدم لا يظهر ولو رجع من الاستعلام.
        if (!actor.IsSuperAdmin)
            rows = rows.Where(row => row.BranchId is { } id && actor.CanAccessBranch(id)).ToList();
        return PayrollPaymentMethodReport.Build(rows, branchId, from, to);
    }

    public async Task<string> ExportPaymentMethodSummaryCsvAsync(ActorContext actor,
        Guid? branchId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        (await PaymentMethodSummaryAsync(actor, branchId, from, to, ct)).ToCsv();
}
