using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>أجزاء مستخرجة من حساب الموظف: التراكمي الضريبي واستهلاك الخصومات.</summary>
public sealed partial class PayrollRunCalculationService
{
    private async Task<((decimal Taxable, decimal Withheld) Ytd, decimal CarriedCredit)>
        ResolveTaxYearToDateAsync(PayrollRun run, Employee employee,
            PayrollTaxPeriodKey period, string scopeType,
            Guid? taxBranchId, Guid? policyId, Guid? treatmentId,
            PayrollEmployeeProfile? profile, PayrollTaxSettings? taxSettings,
            PayrollTaxBalance? previousBalance, CancellationToken ct)
    {
        // المرحلة 1 — لا حذف مبكر لحركات ضريبة الدورة: تُستبعد حركات هذه
        // الدورة من قراءة التراكمي أدناه (excludeRunId) وتبقى في مكانها حتى
        // ينجح حساب الموظف، فيحذفها ReplaceTaxTransactions ويكتب الجديدة
        // ذرياً في معاملة واحدة؛ فشل الحساب يترك التراكمي متسقاً كما كان.
        // سياسة نقل الرصيد بين الفروع (B4): في نطاق الفرع مع CARRY_FORWARD يتبع
        // التراكمي السنوي الموظف عبر كل الفروع (حركات السنة كلها) ويُحمل الرصيد
        // الدائن من الفرع السابق كرصيد افتتاحي تحت الفرع الجديد؛ ومع RESET (أو
        // نطاق الشركة حيث الفرع لا يفرّق) يبدأ من رصيد الفرع الحالي فقط كما قبل.
        // الغياب التام لإعداد السنة يقع على CARRY_FORWARD (الافتراضي الموثق).
        var carryForward = string.Equals(
            taxSettings?.BranchCarryPolicy ?? PayrollTaxBranchCarryPolicies.CarryForward,
            PayrollTaxBranchCarryPolicies.CarryForward, StringComparison.OrdinalIgnoreCase);
        var carryAcrossBranches = scopeType == PayrollTaxScopes.Branch && carryForward;
        (decimal Taxable, decimal Withheld) ytd;
        if (carryAcrossBranches)
        {
            ytd = await _statutory.GetTaxYearToDateAcrossScopesAsync(employee.Id, period.TaxPeriodId,
                policyId, treatmentId, profile?.NationalId, run.Id, ct);
        }
        else
        {
            var scoped = await _statutory.GetTaxYearToDateAsync(employee.Id, period.TaxPeriodId,
                scopeType, taxBranchId, policyId, treatmentId, profile?.NationalId, run.Id, ct);
            ytd = (scoped.Taxable, scoped.Withheld);
        }
        var carriedCredit = 0m;
        if (carryAcrossBranches && previousBalance is null)
        {
            var otherBalances = await _statutory.ListTaxBalancesForYearAsync(employee.Id,
                period.TaxPeriodId, policyId, treatmentId, profile?.NationalId, ct);
            carriedCredit = otherBalances
                .Where(b => b.BranchId != taxBranchId)
                .OrderByDescending(b => b.TaxWithheldYtd).ThenByDescending(b => b.TaxableIncomeYtd)
                .FirstOrDefault()?.CreditBalance ?? 0m;
        }
        return (ytd, carriedCredit);
    }

    private async Task ConsumeDeductionsAsync(PayrollRun run, Employee employee,
        IReadOnlyList<PayrollItem> items, PayrollCalculationBreakdown breakdown,
        IReadOnlyList<DueAdvanceInstallmentRow> dueAdvanceInstallments,
        IReadOnlyList<DuePenaltyRow> duePenalties,
        IReadOnlyList<DueEmployeeSessionRow> dueEmployeeSessions,
        ActorContext? actor, CancellationToken ct)
    {
        // استهلاك الأقساط والجزاءات المخصومة فعلاً في هذه الدورة (upsert بلا حذف) — الإصلاح 1.
        var loanItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        var penaltyItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        var sessionItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, "EMPLOYEE_SESSION_DEDUCTION", StringComparison.OrdinalIgnoreCase));
        await _advances.ConsumePayrollDeductionsAsync(new PayrollEngineConsumptionInput(
            run.Id, employee.Id, run.SalaryTo,
            loanItem?.Id, loanItem?.AccountId, penaltyItem?.Id, penaltyItem?.AccountId,
            dueAdvanceInstallments, duePenalties,
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount),
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount),
            sessionItem?.Id, sessionItem?.AccountId, dueEmployeeSessions,
            breakdown.Lines
                .Where(x => string.Equals(x.Code, "EMPLOYEE_SESSION_DEDUCTION", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Amount)),
            actor?.UserId, ct);
    }
}
