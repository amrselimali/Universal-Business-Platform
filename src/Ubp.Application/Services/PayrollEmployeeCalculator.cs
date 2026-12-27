using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// حاسبة موظف واحد: تُجمّع بنود المرتب (المعادلات) مع محركات الضريبة والتأمينات والتأمين الصحي
/// وتُخرج تفصيلاً قابلاً للتفسير. لا تكتب أي شيء في قاعدة البيانات — التشغيل والمحاكاة يستخدمانها معاً
/// حتى لا تختلف نتيجة الشاشة عن نتيجة الدورة.
/// </summary>
public sealed partial class PayrollEmployeeCalculator
{
    private readonly PayrollCalculationOrchestrator _orchestrator;
    private readonly PayrollCalculationEngines _engines;
    private readonly PayrollExpressionEvaluator _evaluator;

    public PayrollEmployeeCalculator(PayrollCalculationOrchestrator orchestrator,
        PayrollCalculationEngines engines, PayrollExpressionEvaluator evaluator)
    {
        _orchestrator = orchestrator;
        _engines = engines;
        _evaluator = evaluator;
    }

    public PayrollCalculationBreakdown Calculate(PayrollEmployeeCalculationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.CurrencyCode))
            throw new ArgumentException("Payroll currency is required.", nameof(input));

        var notes = new List<string>();
        var lines = new List<PayrollCalculationLine>();
        var gross = 0m;
        var taxable = 0m;
        var insurable = 0m;
        var deductions = 0m;
        var employerBorne = 0m;

        if (input.SalarySuspended)
        {
            notes.Add("PAYROLL_SALARY_SUSPENDED");
            return new PayrollCalculationBreakdown
            {
                EmployeeId = input.EmployeeId, CurrencyCode = input.CurrencyCode,
                Lines = Array.Empty<PayrollCalculationLine>(), Notes = notes
            };
        }

        var itemInputs = BuildItemInputs(input);
        if (input.Items.Count > 0)
        {
            var result = _orchestrator.Calculate(new PayrollCalculationRequest
            {
                EmployeeId = input.EmployeeId, CurrencyCode = input.CurrencyCode,
                Items = input.Items, Versions = input.Versions, Formulas = input.Formulas,
                Inputs = itemInputs, ItemAdjustments = input.ItemAdjustments,
                AsOfDate = input.AsOfDate,
                CalculationVersion = input.CalculationVersion
            });
            var byCode = input.Items.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
            foreach (var line in result.Lines)
            {
                if (!byCode.TryGetValue(line.ItemCode, out var item)) continue;
                var isEmployerCost = item.EmployerBorne || !item.AffectsNetSalary;
                var kind = item.EmployerBorne
                    ? PayrollLineKinds.Employer
                    : item.CategoryCode.Equals("earning", StringComparison.OrdinalIgnoreCase)
                        ? PayrollLineKinds.Earning
                        : PayrollLineKinds.Deduction;

                if (item.EmployerBorne)
                {
                    // تحمّل الشركة الجزئي: النسبة/المبلغ/الحد الأقصى — والباقي يُحمَّل على الموظف كخصم.
                    var employerShare = ApplyShoulder(line.Amount, item.Id, input);
                    var employeeShare = line.Amount - employerShare;
                    employerBorne += employerShare;
                    if (employeeShare > 0)
                    {
                        deductions += employeeShare;
                        lines.Add(new PayrollCalculationLine
                        {
                            Code = $"{item.Code}_EMPLOYEE_SHARE",
                            NameAr = $"{item.NameAr} — الجزء غير المتحمل",
                            Kind = PayrollLineKinds.Deduction, Amount = employeeShare,
                            Explanation = "gross-up-shoulder"
                        });
                    }
                }
                else if (item.AffectsNetSalary && kind == PayrollLineKinds.Earning) gross += line.Amount;
                else if (item.AffectsNetSalary) deductions += line.Amount;

                // الوعاء الضريبي/التأميني: الاستحقاقات فقط — الخصم لا يزيد الوعاء أبداً،
                // والبند غير المؤثر في الصافي لا يؤثر فيه إطلاقاً (وإلا عاد إلى الصافي عبر الضريبة)،
                // والمتحمَّل من الشركة خارج الوعاء كما هو؛ ومبالغ التسويات الموجبة غير الخاضعة
                // تُخصم من وعاء سطر بندها (PayrollAdjustment.IsTaxable/IsInsurable).
                var taxableAmount = 0m;
                var insurableAmount = 0m;
                if (!item.EmployerBorne && item.AffectsNetSalary && kind == PayrollLineKinds.Earning)
                {
                    taxableAmount = item.IsTaxable
                        ? Math.Max(0, line.Amount - input.NonTaxableAdjustments.GetValueOrDefault(item.Code))
                        : 0m;
                    insurableAmount = item.IsInsurable
                        ? Math.Max(0, line.Amount - input.NonInsurableAdjustments.GetValueOrDefault(item.Code))
                        : 0m;
                }
                taxable += taxableAmount;
                insurable += insurableAmount;

                lines.Add(new PayrollCalculationLine
                {
                    Code = item.Code, NameAr = item.NameAr, Kind = kind, Amount = line.Amount,
                    AdjustmentApplied = line.AdjustmentApplied,
                    TaxableAmount = taxableAmount, InsurableAmount = insurableAmount,
                    CostAmount = isEmployerCost ? line.Amount : 0m,
                    FormulaCode = line.FormulaCode,
                    Explanation = $"item:{item.Code};version:{item.Version}" +
                        (string.IsNullOrWhiteSpace(line.Explanation) ? "" : $";{line.Explanation}")
                });
            }
        }

        if (gross == 0m && input.ContractGross > 0)
        {
            gross = input.ContractGross;
            taxable = input.ContractGross;
            insurable = input.ContractInsurable ?? input.ContractGross;
            lines.Add(new PayrollCalculationLine
            {
                Code = "BASIC", NameAr = "الراتب الأساسي حسب العقد", Kind = PayrollLineKinds.Earning,
                Amount = input.ContractGross, TaxableAmount = taxable,
                InsurableAmount = insurable, Explanation = "contract"
            });
        }

        if (input.EmployerBorneAmount > 0) employerBorne += input.EmployerBorneAmount;

        var healthRule = input.HealthInsuranceApplicable && input.SubjectToHealthInsurance ? input.HealthRule : null;
        var socialBasis = input.ContractInsurable ?? insurable;
        var social = input.SubjectToSocialInsurance
            ? _engines.CalculateInsurance(socialBasis, input.InsurancePolicy, input.InsuranceBrackets)
            : new InsuranceCalculation(0m, 0m, Math.Max(0, socialBasis));
        if (input.SubjectToSocialInsurance && input.InsurancePolicy is null) notes.Add("PAYROLL_INSURANCE_POLICY_MISSING");

        var healthBasis = gross;
        if (healthRule is not null)
        {
            healthBasis = _engines.EvaluateHealthBasis(healthRule.BasisExpression,
                BuildConditionVariables(input, gross, taxable, insurable), gross);
        }
        var healthCalc = _engines.CalculateHealthInsurance(healthBasis, healthRule);
        if (healthRule is null && input.HealthInsuranceApplicable && input.SubjectToHealthInsurance) notes.Add("PAYROLL_HEALTH_RULE_MISSING");

        var conditionVariables = BuildConditionVariables(input, gross, taxable, insurable);
        // أيام العمل منذ بداية السنة (30/360) للسنوية: القيمة المحسوبة من المتصل
        // (بها تاريخ التعيين) أولاً؛ وإن غابت اشتُقت من الفترة بافتراض التعيين
        // قبل بداية السنة — فيكفي ذلك لمسارات بلا تاريخ تعيين (Gross-up التجريبي).
        var daysWorkedYtd = input.DaysWorkedYtd > 0
            ? input.DaysWorkedYtd
            : PayrollCalculationEngines.TaxYearDaysWorked(
                new DateOnly(input.PeriodTo.Year, 1, 1), null, input.PeriodTo);
        // أقساط التأمين (مكوّن INSURANCE_PREMIUMS في معادلة الوعاء): من مدخل
        // المرتبات INSURANCE_PREMIUMS إن وُجد، وإلا صفر.
        var insurancePremiums = input.Inputs.GetValueOrDefault("INSURANCE_PREMIUMS");
        PayrollTaxComputation tax;
        var treatment = input.TaxTreatment;
        if (!input.SubjectToPayrollTax)
        {
            // الشركة غير خاضعة لضريبة المرتبات (0268): الضريبة صفر حتى مع وجود
            // سياسة ومعادلة وعاء — وبلا رفض لغياب المعادلة.
            tax = new PayrollTaxComputation();
        }
        else if (treatment is not null)
        {
            // معاملة الموظف تحدد طريقة الحساب وسياستها؛ كود غير موجود أو سياسة ناقصة
            // يرفضهما محرك الحل قبل الوصول هنا — لا وقوع صامت على سياسة الشركة.
            tax = _engines.CalculateTaxWithTreatment(taxable, treatment, input.TaxPolicy,
                input.TaxExemptions, input.TaxableIncomeYtd, input.TaxWithheldYtd,
                input.TaxCreditBalance, conditionVariables, input.AsOfDate,
                daysWorkedYtd, input.TaxBaseComponents, social.EmployeeShare, insurancePremiums);
            notes.Add(treatment.CalculationMethod switch
            {
                PayrollTaxTreatmentMethods.Exempt => "PAYROLL_TAX_TREATMENT_EXEMPT",
                PayrollTaxTreatmentMethods.Flat or PayrollTaxTreatmentMethods.Flat10OnAccount
                    => "PAYROLL_TAX_TREATMENT_FLAT",
                _ => "PAYROLL_TAX_TREATMENT_BRACKETS"
            });
        }
        else if (input.TaxPolicy is null)
        {
            tax = new PayrollTaxComputation();
            if (taxable > 0) notes.Add("PAYROLL_TAX_POLICY_MISSING");
        }
        else
        {
            tax = _engines.CalculateCumulativeTax(taxable, input.TaxPolicy, input.TaxExemptions,
                input.TaxableIncomeYtd, input.TaxWithheldYtd, input.TaxCreditBalance,
                conditionVariables, input.AsOfDate,
                daysWorkedYtd, input.TaxBaseComponents, social.EmployeeShare, insurancePremiums);
            if (!input.TaxPolicy.Cumulative) notes.Add("PAYROLL_TAX_NON_CUMULATIVE");
        }

        if (social.EmployeeShare != 0)
            lines.Add(new PayrollCalculationLine
            {
                Code = "SOCIAL_INSURANCE_EMPLOYEE", NameAr = "تأمينات اجتماعية — حصة الموظف",
                Kind = PayrollLineKinds.Insurance, Amount = social.EmployeeShare,
                Explanation = input.InsurancePolicy is null
                    ? $"basis:{social.Basis:0.00}"
                    : $"policy:{input.InsurancePolicy.Code};v{input.InsurancePolicy.Version};basis:{social.Basis:0.00}"
            });
        if (social.EmployerShare != 0)
            lines.Add(new PayrollCalculationLine
            {
                Code = "SOCIAL_INSURANCE_EMPLOYER", NameAr = "تأمينات اجتماعية — حصة صاحب العمل",
                Kind = PayrollLineKinds.Employer, Amount = social.EmployerShare,
                CostAmount = social.EmployerShare,
                Explanation = input.InsurancePolicy is null
                    ? null
                    : $"policy:{input.InsurancePolicy.Code};v{input.InsurancePolicy.Version}"
            });
        if (healthCalc.EmployeeShare != 0)
            lines.Add(new PayrollCalculationLine
            {
                Code = "HEALTH_INSURANCE_EMPLOYEE", NameAr = "تأمين صحي شامل — حصة الموظف",
                Kind = PayrollLineKinds.HealthInsurance, Amount = healthCalc.EmployeeShare,
                Explanation = (healthRule is null ? "" : $"rule:{healthRule.Code};") +
                    $"basis:{healthCalc.Basis:0.00}"
            });
        if (healthCalc.EmployerShare != 0)
            lines.Add(new PayrollCalculationLine
            {
                Code = "HEALTH_INSURANCE_EMPLOYER", NameAr = "تأمين صحي شامل — حصة صاحب العمل",
                Kind = PayrollLineKinds.Employer, Amount = healthCalc.EmployerShare,
                CostAmount = healthCalc.EmployerShare,
                Explanation = healthRule is null ? null : $"rule:{healthRule.Code}"
            });
        if (tax.CurrentDue != 0)
            lines.Add(new PayrollCalculationLine
            {
                Code = "INCOME_TAX", NameAr = "ضريبة الدخل",
                Kind = PayrollLineKinds.Tax, Amount = tax.CurrentDue,
                Explanation = input.TaxPolicy is null
                    ? (treatment is null ? null : $"treatment:{treatment.Code}")
                    : $"policy:{input.TaxPolicy.Code};v{input.TaxPolicy.Version};ytd:{tax.PreviouslyWithheld}" +
                      (treatment is null ? "" : $";treatment:{treatment.Code}") +
                      $";taxable:{tax.TaxableIncome:0.00};exempt:{tax.ExemptAmount:0.00};cumulative-due:{tax.CumulativeDue:0.00}"
            });
        if (tax.CreditBalance > 0)
            lines.Add(new PayrollCalculationLine
            {
                Code = "INCOME_TAX_CREDIT", NameAr = "رصيد ضريبي دائن مُرحّل",
                Kind = PayrollLineKinds.Informational, Amount = tax.CreditBalance,
                Explanation = "carried-forward-inside-tax-year"
            });

        var employeeDeductions = deductions + social.EmployeeShare + healthCalc.EmployeeShare + tax.CurrentDue;
        var net = gross - employeeDeductions;
        // تقريب صرف فعلي للصافي (0294) — التفاصيل في جزء Rounding.
        (gross, net) = ApplyNetRounding(gross, net, input.NetRoundingStep, lines);
        if (net < 0) notes.Add("PAYROLL_NET_NEGATIVE");
        var employerCost = gross + social.EmployerShare + healthCalc.EmployerShare + employerBorne;

        // لا إجمالي سالب ولا خصومات سالبة في النتيجة: بند يسمح بالسالب (allow_negative)
        // قد يقلب أحد الجانبين. يُعاد التعبير عن المجموع السالب في الجانب الآخر
        // **بالصافي نفسه** (خصم سالب = استحقاق، واستحقاق سالب = خصم)، فلا يتغير
        // صافي الموظف ولا رقم في أي تقرير، ويسقط حارس المستودع الذي كان يُفشل الموظف.
        if (gross < 0)
        {
            deductions -= gross;
            gross = 0m;
        }
        if (deductions < 0)
        {
            gross -= deductions;
            deductions = 0m;
        }

        return new PayrollCalculationBreakdown
        {
            EmployeeId = input.EmployeeId,
            CurrencyCode = input.CurrencyCode,
            GrossAmount = decimal.Round(gross, 2),
            DeductionsAmount = decimal.Round(employeeDeductions, 2),
            NetAmount = decimal.Round(net, 2),
            EmployerCost = decimal.Round(employerCost, 2),
            TaxableIncome = taxable,
            TaxFormulaBase = tax.TaxableIncome,
            TaxExemptAmount = tax.ExemptAmount,
            // السياسة غير التراكمية: الرصيد المحفوظ يحمل وعاء الفترة فقط لا تراكمي السنة.
            TaxableIncomeYtd = input.TaxPolicy is { Cumulative: false }
                ? tax.TaxableIncome
                : input.TaxableIncomeYtd + tax.TaxableIncome,
            TaxCumulativeDue = tax.CumulativeDue,
            TaxPreviouslyWithheld = tax.PreviouslyWithheld,
            TaxCurrent = tax.CurrentDue,
            TaxCreditBalance = tax.CreditBalance,
            InsurableBase = social.Basis,
            HealthInsuranceBasis = healthCalc.Basis,
            EmployeeInsurance = social.EmployeeShare,
            EmployerInsurance = social.EmployerShare,
            EmployeeHealthInsurance = healthCalc.EmployeeShare,
            EmployerHealthInsurance = healthCalc.EmployerShare,
            TaxPolicyCode = input.TaxPolicy?.Code,
            TaxTreatmentCode = treatment?.Code,
            InsurancePolicyCode = input.InsurancePolicy?.Code,
            HealthRuleCode = healthRule?.Code,
            Lines = lines,
            Notes = notes
        };
    }
}
