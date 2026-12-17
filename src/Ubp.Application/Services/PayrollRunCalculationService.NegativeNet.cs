using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// الصافي السالب في الدورة (0313): يُسجَّل سلفة على الموظف مصدرها الدورة وتُخصم في
/// الدورة القادمة، بلا إيقاف للحساب ولا للاعتماد. الملاحظة تنبيه غير مانع، والسلفة
/// واحدة لكل (دورة، موظف) فلا تتكرر بإعادة الحساب.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    /// <summary>أول يوم من الشهر التالي لنهاية مرتب الدورة — استحقاق قسط الصافي السالب.</summary>
    internal static DateOnly NegativeNetDueDate(DateOnly salaryTo) =>
        new DateOnly(salaryTo.Year, salaryTo.Month, 1).AddMonths(1);

    /// <summary>
    /// يمرّ على نتائج الدورة بعد الحساب: كل صافي سالب يأخذ سلفة (مصدرها الدورة) وتنبيه
    /// غير مانع؛ وكل مسودة سلفة لم يعد صافي موظفها سالباً تُلغى. دورات التسوية مستثناة
    /// لأن صافيها السالب بطبيعته استرداد من الموظف لا ديناً عليه.
    /// </summary>
    private async Task ApplyNegativeNetAdvancesAsync(PayrollRun run, CancellationToken ct)
    {
        if (PayrollRunTypes.IsAdjustment(run.RunType)) return;

        var results = await _runs.ListResultsAsync(run.Id, ct);
        var negatives = results.Where(x => x.NetAmount < 0).ToList();
        var existing = await _runs.ListNegativeNetAdvancesAsync(run.Id, ct);
        var dueDate = NegativeNetDueDate(run.SalaryTo);

        foreach (var stale in existing.Where(x =>
                     x.Status == "draft" && negatives.All(n => n.EmployeeId != x.EmployeeId)))
            await _runs.CancelNegativeNetAdvanceAsync(stale.Id, ct);

        foreach (var result in negatives)
        {
            var employee = await _employees.GetAsync(result.EmployeeId, ct);
            // الموظف بلا فرع لا يدخل الترحيل أصلاً (يُرفض هناك برسالة) فلا سلفة له.
            if (employee?.BranchId is not { } branchId) continue;
            var profile = await _foundation.GetProfileAsync(result.EmployeeId, ct);
            var terminated = profile?.Status == PayrollEmployeeStatuses.Terminated;
            var amount = decimal.Round(-result.NetAmount, 2);
            if (amount <= 0) continue;

            await _runs.UpsertNegativeNetAdvanceAsync(run.Id, result.EmployeeId, branchId, amount,
                run.SalaryTo, terminated ? null : dueDate,
                terminated
                    ? "صافي سالب في دورة — ذمة على الموظف المنتهية خدمته تُحصَّل من شاشة السلف"
                    : $"صافي سالب في دورة {run.SalaryFrom:yyyy-MM-dd} — {run.SalaryTo:yyyy-MM-dd}",
                run.CreatedBy, ct);

            await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning, "PAYROLL_NET_NEGATIVE",
                NegativeNetMessageAr(employee, result, amount, terminated, dueDate),
                NegativeNetMessageEn(employee, result, amount, terminated, dueDate), ct);
        }
    }

    private static string NegativeNetMessageAr(Employee employee, PayrollResult result,
        decimal amount, bool terminated, DateOnly dueDate) =>
        terminated
            ? $"{NameAr(employee)}: صافي سالب ({result.NetAmount:0.00}) — تم تحويله لسلفة على " +
              "الموظف مصدرها هذه الدورة، وتُحصَّل من شاشة السلف لأن خدمته منتهية."
            : $"{NameAr(employee)}: صافي سالب ({result.NetAmount:0.00}) — تم تحويله لسلفة " +
              $"بقيمة {amount:0.00} مصدرها هذه الدورة، وتُرحَّل للدورة القادمة " +
              $"({dueDate:yyyy-MM-dd}) وتُخصم تلقائياً.";

    private static string NegativeNetMessageEn(Employee employee, PayrollResult result,
        decimal amount, bool terminated, DateOnly dueDate) =>
        terminated
            ? $"{NameEn(employee)}: negative net pay ({result.NetAmount:0.00}) — converted to an " +
              "employee advance sourced from this run; collected from the advances screen " +
              "because their service has ended."
            : $"{NameEn(employee)}: negative net pay ({result.NetAmount:0.00}) — converted to an " +
              $"advance of {amount:0.00} sourced from this run, carried to the next run " +
              $"({dueDate:yyyy-MM-dd}) and deducted automatically.";
}
