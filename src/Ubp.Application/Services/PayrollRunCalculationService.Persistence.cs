using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed partial class PayrollRunCalculationService
{
    private async Task PersistResultAsync(PayrollRun run, Employee employee,
        PayrollCalculationBreakdown breakdown, string calculationVersion, CancellationToken ct)
    {
        await _runs.UpsertResultAsync(new PayrollResult
        {
            Id = Guid.NewGuid(), PayrollRunId = run.Id, EmployeeId = employee.Id,
            CurrencyCode = breakdown.CurrencyCode, GrossAmount = breakdown.GrossAmount,
            DeductionsAmount = breakdown.DeductionsAmount, NetAmount = breakdown.NetAmount,
            CalculationVersion = calculationVersion
        }, ct);

        var details = breakdown.Lines.Select(line => new PayrollResultDetail
        {
            Id = Guid.NewGuid(), ItemCode = line.Code, Amount = line.Amount,
            FormulaReference = ResultReference(line)
        }).ToList();
        details.Add(new PayrollResultDetail
        {
            Id = Guid.NewGuid(), ItemCode = "EMPLOYER_COST", Amount = breakdown.EmployerCost,
            FormulaReference = "gross+employer_insurance+employer_health+borne"
        });
        if (breakdown.TaxCreditBalance > 0)
            details.Add(new PayrollResultDetail
            {
                Id = Guid.NewGuid(), ItemCode = "TAX_CREDIT_CARRIED", Amount = breakdown.TaxCreditBalance,
                FormulaReference = "carry-forward"
            });
        // الأوعية تُثبَّت في السطور ليمكن إخراج تقرير التأمين لكل دورة بلا الاعتماد على الأرصدة التراكمية.
        if (breakdown.InsurableBase > 0)
            details.Add(new PayrollResultDetail
            {
                Id = Guid.NewGuid(), ItemCode = "INSURABLE_BASE", Amount = breakdown.InsurableBase,
                FormulaReference = "insurance-basis"
            });
        if (breakdown.HealthInsuranceBasis > 0)
            details.Add(new PayrollResultDetail
            {
                Id = Guid.NewGuid(), ItemCode = "HEALTH_INSURANCE_BASE", Amount = breakdown.HealthInsuranceBasis,
                FormulaReference = "health-insurance-basis"
            });
        await _runs.SaveResultDetailsAsync(run.Id, employee.Id, details, ct);
    }

    /// <summary>أقصى طول لعمود payroll_result_details.formula_reference.</summary>
    private const int ResultReferenceMaxLength = 100;

    /// <summary>
    /// أثر الحساب المكتوب مع السطر: كود المعادلة ثم شرح السطر. الحد 100 حرف
    /// (عمود formula_reference) — وإن تجاوزه النص الكامل يُكتب تعريف السطر فقط
    /// (كود المعادلة + كود البند) فلا يفشل حساب الموظف بـ 22001 ولا يُقصّ نص
    /// في منتصفه. الأسطر القديمة تبقى كما هي لأن نصوصها أقصر من الحد.
    /// </summary>
    private static string? ResultReference(PayrollCalculationLine line)
    {
        var full = string.Join(";", new[] { line.FormulaCode, line.Explanation }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        if (full.Length == 0) return null;
        if (full.Length <= ResultReferenceMaxLength) return full;
        var minimal = string.Join(";", new[] { line.FormulaCode, $"item:{line.Code}" }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        return minimal.Length <= ResultReferenceMaxLength
            ? minimal : minimal[..ResultReferenceMaxLength];
    }

    /// <summary>
    /// يحفظ الرصيد التراكمي وحركات الضريبة، وحصص التأمين الاجتماعي والصحي.
    /// Idempotency وذرية (المرحلة 1): حركات الدورة القديمة تبقى حتى هنا،
    /// وReplaceTaxTransactions يحذفها ويكتب الجديدة في معاملة واحدة بعد نجاح
    /// الحساب — فلا تتضاعف الأرصدة عند إعادة الحساب ولا يضيع التراكمي عند الفشل.
    /// </summary>
    private async Task PersistStatutoryAsync(PayrollRun run, Employee employee, Guid companyId,
        PayrollTaxPeriodKey period, string scopeType, Guid? taxBranchId,
        PayrollInsurancePolicy? insurancePolicy, PayrollHealthInsuranceRule? healthRule,
        bool healthApplicable, PayrollCalculationBreakdown breakdown, PayrollTaxBalance? previous,
        Guid? policyId, Guid? treatmentId, string? nationalId, CancellationToken ct)
    {
        var balance = new PayrollTaxBalance
        {
            CompanyId = companyId,
            TaxPeriodId = period.TaxPeriodId,
            EmployeeId = employee.Id,
            // (0269) الرقم القومي للشخص — به يُحلّ الرصيد المشترك؛ وبلا رقم قومي NULL.
            NationalId = string.IsNullOrWhiteSpace(nationalId) ? null : nationalId.Trim(),
            ScopeType = scopeType,
            BranchId = taxBranchId,
            PolicyId = policyId,
            TreatmentId = treatmentId,
            TaxableIncomeYtd = breakdown.TaxableIncomeYtd,
            TaxDueYtd = breakdown.TaxCumulativeDue,
            TaxWithheldYtd = breakdown.TaxPreviouslyWithheld + breakdown.TaxCurrent,
            CreditBalance = breakdown.TaxCreditBalance,
            LastRunId = run.Id,
            RowVersion = previous?.RowVersion ?? 0
        };
        await _statutory.SaveTaxBalanceAsync(balance, ct);
        // حركة TAXABLE تسجّل وعاء الفترة الذي حُسبت عليه الضريبة فعلاً (بعد معادلة
        // الوعاء والإعفاءات)، لا إجمالي الخاضع — الرصيد نفسه يتراكم هذا الوعاء،
        // والدورة التالية تقرأ تراكمي السنة من مجموع هذه الحركات؛ تسجيل الإجمالي
        // كان يضخّم التراكمي (10,000 بدل 7,233.33 شهرياً) فيضاعف ضريبة الشهر التالي.
        await _statutory.ReplaceTaxTransactionsAsync(run.Id, employee.Id, period.TaxPeriodId,
            scopeType, taxBranchId, breakdown.TaxFormulaBase, breakdown.TaxCumulativeDue,
            breakdown.TaxCurrent, period.TaxYearCode, policyId, treatmentId, nationalId, ct);

        var social = new InsuranceContributions(breakdown.InsurableBase,
            breakdown.EmployeeInsurance, breakdown.EmployerInsurance);
        var health = new InsuranceContributions(breakdown.HealthInsuranceBasis,
            breakdown.EmployeeHealthInsurance, breakdown.EmployerHealthInsurance);
        await _statutory.ReplaceInsuranceBalancesAsync(run.Id, companyId, employee.Id, employee.BranchId,
            scopeType, insurancePolicy, social, healthApplicable ? healthRule : null, health,
            period.From, ct);
    }

    private async Task AuditEmployeeAsync(ActorContext? actor, PayrollRun run, Employee employee,
        PayrollCalculationBreakdown breakdown, string calculationVersion, CancellationToken ct)
    {
        if (actor is null) return;
        await _audit.WriteAsync(actor, "payroll_run_results", $"{run.Id}:{employee.Id}", "CALCULATE",
            null, new
            {
                employee_id = employee.Id,
                gross = breakdown.GrossAmount,
                net = breakdown.NetAmount,
                tax = breakdown.TaxCurrent,
                insurance = breakdown.EmployeeInsurance,
                health = breakdown.EmployeeHealthInsurance,
                employer_cost = breakdown.EmployerCost,
                tax_policy = breakdown.TaxPolicyCode,
                tax_treatment = breakdown.TaxTreatmentCode,
                insurance_policy = breakdown.InsurancePolicyCode,
                health_rule = breakdown.HealthRuleCode,
                version = calculationVersion
            }, ct);
    }
}
