using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء من PayrollCalculationEngines — الضريبة بمعاملة الموظف (تقسيم لسقف 300 سطر).</summary>
public sealed partial class PayrollCalculationEngines
{
    /// <summary>
    /// ضريبة تراكمية مع معاملة الموظف:
    /// - بلا معاملة: نفس CalculateCumulativeTax تماماً (سياسة الشركة السارية).
    /// - EXEMPT: ضريبة صفر مع تثبيت الوعاء الخاضع كما هو.
    /// - FLAT / FLAT_10_ON_ACCOUNT: نسبة × الوعاء التراكمي (بلا إعفاءات — 10% تحت
    ///   الحساب تُحسب على إجمالي الاستحقاقات وتُسوَّى عند جهة العمل الأصلية).
    ///   النسبة المخزنة إلزامية؛ غيابها يرفض الحساب باسم المعاملة (بلا افتراضي).
    /// - BRACKETS: شرائح سياسة المعاملة؛ وإن كانت المعاملة لا تستحق الإعفاء الشخصي
    ///   تُستبعد صفوف الإعفاء الشخصي المميَّزة (is_personal_exemption) فقط.
    /// </summary>
    public PayrollTaxComputation CalculateTaxWithTreatment(decimal taxableIncome,
        PayrollTaxTreatment? treatment, PayrollTaxPolicy? policy,
        IEnumerable<PayrollTaxExemption>? exemptions,
        decimal taxableIncomeYtd, decimal taxWithheldYtd, decimal creditBalance,
        IReadOnlyDictionary<string, decimal>? conditionVariables = null, DateOnly? asOfDate = null,
        int daysWorkedYtd = 0, IReadOnlyList<PayrollTaxBaseComponent>? baseComponents = null,
        decimal employeeInsuranceShare = 0m, decimal insurancePremiums = 0m)
    {
        if (taxableIncome < 0) throw new ArgumentOutOfRangeException(nameof(taxableIncome));
        if (taxableIncomeYtd < 0 || taxWithheldYtd < 0) throw new ArgumentOutOfRangeException(nameof(taxableIncomeYtd));

        if (treatment is null)
            return CalculateCumulativeTax(taxableIncome, policy, exemptions,
                taxableIncomeYtd, taxWithheldYtd, creditBalance, conditionVariables, asOfDate,
                daysWorkedYtd, baseComponents, employeeInsuranceShare, insurancePremiums);

        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Exempt)
            return new PayrollTaxComputation
            {
                TaxableIncome = taxableIncome, ExemptAmount = 0m, CumulativeDue = 0m,
                PreviouslyWithheld = taxWithheldYtd, CurrentDue = 0m,
                CreditBalance = decimal.Round(Math.Max(0, creditBalance), 2,
                    MidpointRounding.AwayFromZero),
                AppliedExemptions = new[] { "TREATMENT_EXEMPT" }
            };

        if (treatment.CalculationMethod is PayrollTaxTreatmentMethods.Flat
            or PayrollTaxTreatmentMethods.Flat10OnAccount)
        {
            // بلا نسبة مخزنة ← رفض صريح باسم المعاملة؛ لا افتراضي صامت (ولا 10%
            // ضمنية) حتى للصفوف القديمة بلا FlatRate.
            var rate = treatment.FlatRate
                ?? throw new InvalidOperationException(
                    $"PAYROLL_TAX_TREATMENT_FLAT_RATE_MISSING: tax treatment '{treatment.Code}' " +
                    $"uses {treatment.CalculationMethod} but has no flat rate configured.");
            var cumulativeTaxable = Math.Max(0, taxableIncomeYtd + taxableIncome);
            var due = decimal.Round(cumulativeTaxable * rate, 2, MidpointRounding.AwayFromZero);
            var credit = Math.Max(0, creditBalance);
            var raw = due - taxWithheldYtd - credit;
            return new PayrollTaxComputation
            {
                TaxableIncome = taxableIncome, ExemptAmount = 0m, CumulativeDue = due,
                PreviouslyWithheld = taxWithheldYtd,
                CurrentDue = decimal.Round(Math.Max(0, raw), 2, MidpointRounding.AwayFromZero),
                CreditBalance = decimal.Round(raw < 0 ? -raw
                    : Math.Max(0, credit - Math.Max(0, due - taxWithheldYtd)), 2,
                    MidpointRounding.AwayFromZero),
                AppliedExemptions = new[] { "TREATMENT_FLAT" }
            };
        }

        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets && policy is null)
            throw new InvalidOperationException("PAYROLL_TAX_POLICY_NOT_FOUND");
        if (!treatment.PersonalExemptionEligible)
            exemptions = (exemptions ?? Array.Empty<PayrollTaxExemption>())
                .Where(x => !x.IsPersonalExemption);

        return CalculateCumulativeTax(taxableIncome, policy, exemptions,
            taxableIncomeYtd, taxWithheldYtd, creditBalance, conditionVariables, asOfDate,
            daysWorkedYtd, baseComponents, employeeInsuranceShare, insurancePremiums);
    }
}
