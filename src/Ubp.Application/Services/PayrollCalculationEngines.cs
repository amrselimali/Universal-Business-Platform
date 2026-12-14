using Ubp.Core.Models;

namespace Ubp.Application.Services;

public sealed record TaxCalculation(decimal CumulativeDue, decimal CurrentDue);
public sealed record InsuranceCalculation(decimal EmployeeShare, decimal EmployerShare, decimal Basis);

/// <summary>
/// المحركات الحسابية للمرتبات: ضريبة الدخل التراكمية والإعفاءات، التأمينات الاجتماعية،
/// التأمين الصحي الشامل، وGross-up / Net-to-Gross. كل الدوال نقية (Pure) بلا أي كتابة،
/// ولا تحتوي نسباً أو حدوداً قانونية ثابتة — كل القيم تأتي من إعدادات مؤرخة.
/// </summary>
public sealed partial class PayrollCalculationEngines
{
    private readonly PayrollExpressionEvaluator _evaluator = new();

    public TaxCalculation CalculateCumulativeTax(decimal taxableCumulative, decimal previousTax,
        decimal previousPeriodsWithheld, IReadOnlyList<(decimal UpperLimit, decimal Rate)> brackets)
    {
        if (taxableCumulative < 0 || previousPeriodsWithheld < 0)
            throw new ArgumentOutOfRangeException(nameof(taxableCumulative));
        var due = ProgressiveTax(taxableCumulative,
            brackets.Select(x => new PayrollTaxBracket { UpperLimit = x.UpperLimit, Rate = x.Rate }).ToArray());
        var current = Math.Max(0, due - previousPeriodsWithheld);
        return new TaxCalculation(due, current);
    }

    /// <summary>
    /// ضريبة تراكمية كاملة: إعفاءات مؤرخة ومشروطة (مع سقوفها)، ثم معادلة الوعاء
    /// المعرّفة من الشاشة (أو تركيبة الإعفاءات كما قبل عند غيابها)، ثم الشرائح،
    /// ثم خصم المسدد سابقاً ورصيد دائن مرحّل. الرصيد السالب لا يُرد نقداً بل
    /// يُرحّل داخل نفس السنة الضريبية.
    ///
    /// التراكم السنوي (المادة 10؛ دليل المصلحة مارس 2026، س5):
    /// في السياسة التراكمية يُسنَّن الوعاء التراكمي عند كل صرفية:
    ///   الوعاء السنوي = الوعاء التراكمي × 360 ÷ أيام العمل منذ بداية السنة
    ///   الضريبة السنوية = الشرائح على الوعاء السنوي (بعد تقريبه لأقرب 10 أقل
    ///   عند تفعيل RoundDownTo10)
    ///   ضريبة الفترة التراكمية = الضريبة السنوية × أيام العمل ÷ 360
    ///   ضريبة هذه الصرفية = ضريبة الفترة التراكمية − المسدد في الفترات السابقة
    /// أيام العمل باتفاقية 30/360 (TaxYearDaysWorked): كل شهر 30 يوماً كحد أقصى
    /// والسنة 360 كحد أقصى، من تاريخ الالتحاق وحتى تاريخ ترك الخدمة.
    /// daysWorkedYtd = 0 تعني بلا سياق أيام (استدعاء مباشر للمحرك): لا سنوية،
    /// والضريبة على الوعاء التراكمي كما قبل — حتى لا تنكسر الاستدعاءات القائمة.
    /// في السياسة غير التراكمية (Cumulative=false): ضريبة الفترة على وعائها فقط،
    /// بلا سنوية وبلا تراكمي وبلا خصم مسدد سابق.
    ///
    /// معادلة الوعاء: baseComponents = null ← تركيبة الإعفاءات كما قبل (مسارات
    /// بلا تحميل للمعادلة)؛ قائمة فارغة مع سياسة ← رفض صريح باسم السياسة؛
    /// وإلا يُمشى على المكوّنات بالترتيب بإشاراتها المخزنة.
    /// </summary>
    public PayrollTaxComputation CalculateCumulativeTax(decimal taxableIncome,
        PayrollTaxPolicy? policy, IEnumerable<PayrollTaxExemption>? exemptions,
        decimal taxableIncomeYtd, decimal taxWithheldYtd, decimal creditBalance,
        IReadOnlyDictionary<string, decimal>? conditionVariables = null, DateOnly? asOfDate = null,
        int daysWorkedYtd = 0, IReadOnlyList<PayrollTaxBaseComponent>? baseComponents = null,
        decimal employeeInsuranceShare = 0m, decimal insurancePremiums = 0m)
    {
        if (taxableIncome < 0) throw new ArgumentOutOfRangeException(nameof(taxableIncome));
        if (taxableIncomeYtd < 0 || taxWithheldYtd < 0) throw new ArgumentOutOfRangeException(nameof(taxableIncomeYtd));
        if (daysWorkedYtd < 0) throw new ArgumentOutOfRangeException(nameof(daysWorkedYtd));

        var applied = new List<string>();
        var exempt = 0m;
        var personalExempt = 0m;
        var variables = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["TAXABLE_INCOME"] = taxableIncome,
            ["TAXABLE_YTD"] = taxableIncomeYtd,
            ["WITHHELD_YTD"] = taxWithheldYtd,
            ["CREDIT_BALANCE"] = creditBalance,
            ["EXEMPTION_AMOUNT"] = 0m
        };
        if (conditionVariables is not null)
            foreach (var pair in conditionVariables) variables[pair.Key] = pair.Value;

        foreach (var exemption in (exemptions ?? Array.Empty<PayrollTaxExemption>())
                     .Where(x => x.IsActive)
                     .Where(x => asOfDate is null ||
                                 (x.EffectiveFrom <= asOfDate && (x.EffectiveTo is null || x.EffectiveTo >= asOfDate)))
                     .OrderBy(x => x.Code))
        {
            if (!ConditionMet(exemption.ConditionExpression, variables)) continue;
            var raw = exemption.ExemptionType.ToLowerInvariant() switch
            {
                "full" or "all" => taxableIncome - exempt,
                "percentage" or "percent" => taxableIncome * (exemption.Percentage ?? 0m),
                _ => exemption.Amount ?? 0m
            };
            // سقف الإعفاء (0264): الأقل بين سقف المبلغ وسقف النسبة × الوعاء عند وجودهما.
            var cap = ExemptionCap(exemption, taxableIncome);
            var amount = cap is { } capValue ? Math.Min(raw, capValue) : raw;
            if (amount <= 0) continue;
            var newExempt = Math.Min(taxableIncome, exempt + amount);
            if (exemption.IsPersonalExemption) personalExempt += newExempt - exempt;
            exempt = newExempt;
            applied.Add(exemption.Code);
            variables["EXEMPTION_AMOUNT"] = exempt;
        }

        decimal currentTaxable;
        if (baseComponents is null)
        {
            // بلا معادلة محمّلة (مسار قديم/تجريبي): الوعاء = إجمالي الفترة ناقص الإعفاءات.
            currentTaxable = Math.Max(0, taxableIncome - exempt);
        }
        else if (baseComponents.Count == 0)
        {
            if (policy is not null)
                throw new InvalidOperationException(
                    $"PAYROLL_TAX_BASE_FORMULA_MISSING: tax policy '{policy.Code}' has no tax base " +
                    "formula rows. Define the base formula for the policy before calculating tax.");
            currentTaxable = Math.Max(0, taxableIncome - exempt);
        }
        else
        {
            currentTaxable = ApplyBaseFormula(baseComponents, taxableIncome, employeeInsuranceShare,
                exempt - personalExempt, personalExempt, insurancePremiums);
        }

        var brackets = policy?.Brackets?.ToArray() ?? Array.Empty<PayrollTaxBracket>();
        var cumulative = policy?.Cumulative ?? true;
        decimal cumulativeTaxable;
        decimal annualizedBase;
        decimal periodDue;
        decimal previouslyWithheld;
        if (cumulative)
        {
            cumulativeTaxable = Math.Max(0, taxableIncomeYtd + currentTaxable);
            previouslyWithheld = taxWithheldYtd;
            if (daysWorkedYtd > 0)
            {
                annualizedBase = cumulativeTaxable * 360m / daysWorkedYtd;
                if (policy?.RoundDownTo10 == true)
                    annualizedBase = Math.Floor(annualizedBase / 10m) * 10m;
                var annualTax = ProgressiveTax(annualizedBase, brackets);
                periodDue = decimal.Round(annualTax * daysWorkedYtd / 360m, 2,
                    MidpointRounding.AwayFromZero);
            }
            else
            {
                // بلا أيام عمل: لا سنوية — الضريبة على الوعاء التراكمي كما قبل.
                annualizedBase = cumulativeTaxable;
                if (policy?.RoundDownTo10 == true)
                    annualizedBase = Math.Floor(annualizedBase / 10m) * 10m;
                periodDue = ProgressiveTax(annualizedBase, brackets);
            }
        }
        else
        {
            // سياسة غير تراكمية: ضريبة الفترة على وعائها فقط.
            cumulativeTaxable = currentTaxable;
            annualizedBase = 0m;
            previouslyWithheld = 0m;
            var baseForBrackets = currentTaxable;
            if (policy?.RoundDownTo10 == true)
                baseForBrackets = Math.Floor(baseForBrackets / 10m) * 10m;
            periodDue = ProgressiveTax(baseForBrackets, brackets);
        }

        var credit = Math.Max(0, creditBalance);
        var rawDue = periodDue - previouslyWithheld - credit;
        var currentDue = Math.Max(0, rawDue);
        var resultingCredit = rawDue < 0
            ? -rawDue
            : Math.Max(0, credit - Math.Max(0, periodDue - previouslyWithheld));

        return new PayrollTaxComputation
        {
            TaxableIncome = currentTaxable,
            ExemptAmount = exempt,
            CumulativeDue = periodDue,
            PreviouslyWithheld = previouslyWithheld,
            CurrentDue = decimal.Round(currentDue, 2, MidpointRounding.AwayFromZero),
            CreditBalance = decimal.Round(resultingCredit, 2, MidpointRounding.AwayFromZero),
            AnnualizedBase = decimal.Round(annualizedBase, 2, MidpointRounding.AwayFromZero),
            DaysWorkedYtd = cumulative ? daysWorkedYtd : 0,
            AppliedExemptions = applied
        };
    }

    /// <summary>سقف إعفاء واحد: الأقل بين سقف المبلغ وسقف النسبة × الوعاء عند وجودهما.</summary>
    private static decimal? ExemptionCap(PayrollTaxExemption exemption, decimal basis)
    {
        decimal? cap = null;
        if (exemption.CapAmount is { } amountCap) cap = amountCap;
        if (exemption.CapPercentage is { } percentCap)
        {
            var percentValue = percentCap * basis;
            cap = cap is null ? percentValue : Math.Min(cap.Value, percentValue);
        }
        return cap;
    }

    /// <summary>
    /// أيام العمل منذ بداية السنة الضريبية حتى نهاية الفترة، باتفاقية 30/360
    /// (دليل المصلحة، مارس 2026، س39 وس40): كل شهر 30 يوماً كحد أقصى، والسنة
    /// 360 يوماً كحد أقصى؛ وتُحسب من تاريخ الالتحاق إن كان داخل السنة، وحتى
    /// تاريخ ترك الخدمة إن كان قبل نهاية الفترة. الشهر الجزئي (تعيين أو ترك وسط
    /// الشهر) يُحسب بأيامه التقويمية الفعلية مقفولة بـ30 (اليوم 31 يُعامل كـ30)؛
    /// فالسنة الكاملة تساوي 360 يوماً بالضبط.
    /// </summary>
    public static int TaxYearDaysWorked(DateOnly taxYearStart, DateOnly? hireDate, DateOnly through,
        DateOnly? serviceEndDate = null)
    {
        var start = hireDate is { } hire && hire > taxYearStart ? hire : taxYearStart;
        var end = serviceEndDate is { } serviceEnd && serviceEnd < through ? serviceEnd : through;
        if (start > end) return 0;
        if (start.Year == end.Year && start.Month == end.Month)
            return Math.Min(30, DayOf30(end.Day) - DayOf30(start.Day) + 1);
        var days = 30 - DayOf30(start.Day) + 1;
        var month = new DateOnly(start.Year, start.Month, 1).AddMonths(1);
        while (month.Year < end.Year || (month.Year == end.Year && month.Month < end.Month))
        {
            days += 30;
            month = month.AddMonths(1);
        }
        days += DayOf30(end.Day);
        return Math.Min(360, Math.Max(0, days));

        static int DayOf30(int day) => Math.Min(30, day);
    }

    /// <summary>
    /// معادلة الوعاء الضريبي (0264): مشي على مكوّنات السياسة بالترتيب، وجمع
    /// المشمول منها فقط بإشارته المخزنة (+1/-1). كود غير معروف أو إشارة غير
    /// صالحة ← رفض صريح. EXEMPTIONS هنا = الإعفاءات غير الشخصية فقط حتى لا
    /// يتضاعف الإعفاء الشخصي إن شمله المستخدم كمكوّن مستقل.
    /// </summary>
    private static decimal ApplyBaseFormula(IReadOnlyList<PayrollTaxBaseComponent> components,
        decimal gross, decimal employeeInsuranceShare, decimal exemptions, decimal personalExemption,
        decimal insurancePremiums)
    {
        var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            [PayrollTaxBaseComponents.Gross] = gross,
            [PayrollTaxBaseComponents.EmployeeInsuranceShare] = employeeInsuranceShare,
            [PayrollTaxBaseComponents.Exemptions] = exemptions,
            [PayrollTaxBaseComponents.PersonalExemption] = personalExemption,
            [PayrollTaxBaseComponents.InsurancePremiums] = insurancePremiums
        };
        var total = 0m;
        foreach (var component in components
                     .OrderBy(x => x.SortOrder)
                     .ThenBy(x => x.ComponentCode, StringComparer.OrdinalIgnoreCase))
        {
            if (!component.IsIncluded) continue;
            if (!PayrollTaxBaseComponents.IsKnown(component.ComponentCode))
                throw new InvalidOperationException(
                    $"PAYROLL_TAX_BASE_COMPONENT_UNKNOWN: unknown tax base component " +
                    $"'{component.ComponentCode}'.");
            if (component.Sign is not (1 or -1))
                throw new InvalidOperationException(
                    $"PAYROLL_TAX_BASE_COMPONENT_SIGN_INVALID: component '{component.ComponentCode}' " +
                    $"has invalid sign {component.Sign} (expected +1 or -1).");
            total += component.Sign * values[component.ComponentCode];
        }
        return Math.Max(0, total);
    }

    public InsuranceCalculation CalculateInsurance(decimal basis, decimal employeeRate,
        decimal employerRate, decimal? minimum = null, decimal? maximum = null)
    {
        // المرحلة 1: وعاء صفري (لا دخل) لا يرفعه الحد الأدنى — لا تأمين بلا دخل.
        if (basis <= 0) return new InsuranceCalculation(0m, 0m, 0m);
        var effectiveBasis = Math.Clamp(basis, minimum ?? decimal.MinValue, maximum ?? decimal.MaxValue);
        if (effectiveBasis < 0) effectiveBasis = 0;
        return new InsuranceCalculation(
            decimal.Round(effectiveBasis * employeeRate, 2, MidpointRounding.AwayFromZero),
            decimal.Round(effectiveBasis * employerRate, 2, MidpointRounding.AwayFromZero),
            effectiveBasis);
    }

    /// <summary>
    /// التأمينات بسياسة: بلا شرائح متدرجة ← نسبتا السياسة + الحدين كما قبل؛
    /// وإن وُجدت صفوف في payroll_insurance_brackets للسياسة تُطبَّق النسب
    /// المتدرجة على شرائح الوعاء لكل طرف (الطرف بلا شرائح يقع على نسبة السياسة).
    /// الحدّان الأدنى والأقصى للوعاء من السياسة يُطبَّقان قبل التدرج في الحالتين.
    /// </summary>
    public InsuranceCalculation CalculateInsurance(decimal basis, PayrollInsurancePolicy? policy,
        IReadOnlyList<PayrollInsuranceBracket>? brackets = null)
    {
        if (policy is null)
            return new InsuranceCalculation(0m, 0m, Math.Max(0, basis));
        // المرحلة 1: وعاء صفري (لا دخل) لا يرفعه الحد الأدنى — لا تأمين بلا دخل.
        if (basis <= 0) return new InsuranceCalculation(0m, 0m, 0m);
        var effectiveBasis = Math.Clamp(basis, policy.MinimumBasis ?? decimal.MinValue,
            policy.MaximumBasis ?? decimal.MaxValue);
        if (effectiveBasis < 0) effectiveBasis = 0;
        if (brackets is not { Count: > 0 })
            return new InsuranceCalculation(
                decimal.Round(effectiveBasis * policy.EmployeeRate, 2, MidpointRounding.AwayFromZero),
                decimal.Round(effectiveBasis * policy.EmployerRate, 2, MidpointRounding.AwayFromZero),
                effectiveBasis);
        var employeeBrackets = brackets
            .Where(b => string.Equals(b.Side, "EMPLOYEE", StringComparison.OrdinalIgnoreCase)).ToArray();
        var employerBrackets = brackets
            .Where(b => string.Equals(b.Side, "EMPLOYER", StringComparison.OrdinalIgnoreCase)).ToArray();
        var employeeShare = employeeBrackets.Length == 0
            ? decimal.Round(effectiveBasis * policy.EmployeeRate, 2, MidpointRounding.AwayFromZero)
            : GraduatedInsurance(effectiveBasis, employeeBrackets);
        var employerShare = employerBrackets.Length == 0
            ? decimal.Round(effectiveBasis * policy.EmployerRate, 2, MidpointRounding.AwayFromZero)
            : GraduatedInsurance(effectiveBasis, employerBrackets);
        return new InsuranceCalculation(employeeShare, employerShare, effectiveBasis);
    }

    /// <summary>نسب متدرجة: كل شريحة تُحاسَب على الجزء من الوعاء الواقع بين حدّيها فقط.</summary>
    private static decimal GraduatedInsurance(decimal basis, IReadOnlyList<PayrollInsuranceBracket> brackets)
    {
        var total = 0m;
        foreach (var bracket in brackets
                     .OrderBy(b => b.LowerLimit ?? 0m)
                     .ThenBy(b => b.UpperLimit ?? decimal.MaxValue))
        {
            var lower = Math.Max(0, bracket.LowerLimit ?? 0m);
            var upper = bracket.UpperLimit ?? decimal.MaxValue;
            if (upper <= lower) continue;
            var segment = Math.Min(basis, upper) - lower;
            if (segment > 0) total += segment * (bracket.Rate ?? 0m);
        }
        return decimal.Round(total, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>التأمين الصحي الشامل مستقل تماماً: وعاؤه معادلة قابلة للإعداد.</summary>
    public InsuranceCalculation CalculateHealthInsurance(decimal basis, PayrollHealthInsuranceRule? rule)
    {
        if (rule is null) return new InsuranceCalculation(0m, 0m, Math.Max(0, basis));
        var coveredBasis = Math.Max(0, basis);
        return new InsuranceCalculation(
            decimal.Round(coveredBasis * rule.EmployeeRate, 2, MidpointRounding.AwayFromZero),
            decimal.Round(coveredBasis * rule.EmployerRate, 2, MidpointRounding.AwayFromZero),
            coveredBasis);
    }

    /// <summary>يقيّم وعاء التأمين الصحي كمعادلة (مثال: GROSS أو GROSS - EXEMPT_ALLOWANCES).</summary>
    public decimal EvaluateHealthBasis(string? expression, IReadOnlyDictionary<string, decimal> variables,
        decimal fallback)
    {
        if (string.IsNullOrWhiteSpace(expression)) return fallback;
        try
        {
            return Math.Max(0, _evaluator.Evaluate(expression, variables));
        }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or DivideByZeroException)
        {
            return fallback;
        }
    }

    /// <summary>Net-to-Gross: بحث ثنائي على إجمالي يُنتج صافياً مستهدفاً مع كشف عدم الرتابة.</summary>
    public NetToGrossSolution SolveNetToGross(decimal targetNet, decimal fixedDeductions,
        Func<decimal, decimal> netForGross, decimal tolerance = 0.01m, int maxIterations = 100)
    {
        if (targetNet < 0) throw new ArgumentOutOfRangeException(nameof(targetNet));
        if (tolerance <= 0 || maxIterations <= 0) throw new ArgumentOutOfRangeException(nameof(tolerance));

        var low = 0m;
        var high = Math.Max(targetNet * 2 + fixedDeductions + 1m, 1m);
        var lowNet = netForGross(low);
        var highNet = netForGross(high);
        var expansions = 0;
        while (highNet < targetNet && expansions < 20)
        {
            low = high;
            lowNet = highNet;
            high *= 2;
            highNet = netForGross(high);
            expansions++;
        }
        if (highNet < targetNet)
            return new NetToGrossSolution { Converged = false, Reason = "NET_TO_GROSS_UNBOUNDED" };
        if (lowNet > targetNet)
            return new NetToGrossSolution { Converged = false, Reason = "NET_TO_GROSS_BELOW_TARGET" };

        for (var i = 1; i <= maxIterations; i++)
        {
            var gross = (low + high) / 2m;
            var net = netForGross(gross);
            if (Math.Abs(net - targetNet) <= tolerance)
                return new NetToGrossSolution
                {
                    Converged = true, Gross = decimal.Round(gross, 4), AchievedNet = net,
                    Difference = net - targetNet, Iterations = i
                };
            if (net < targetNet) low = gross; else high = gross;
        }
        var midpoint = (low + high) / 2m;
        return new NetToGrossSolution
        {
            Converged = false, Gross = decimal.Round(midpoint, 4), AchievedNet = netForGross(midpoint),
            Difference = netForGross(midpoint) - targetNet, Iterations = maxIterations,
            Reason = "NET_TO_GROSS_MAX_ITERATIONS"
        };
    }

    public decimal CalculateGrossUp(decimal targetNet, decimal fixedDeductions,
        Func<decimal, decimal> deductionsForGross, decimal tolerance = 0.0001m, int maxIterations = 100)
    {
        if (targetNet < 0 || tolerance <= 0 || maxIterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetNet));
        var low = targetNet;
        var high = Math.Max(targetNet + fixedDeductions, targetNet * 2 + 1);
        for (var i = 0; i < maxIterations; i++)
        {
            var gross = (low + high) / 2m;
            var net = gross - fixedDeductions - deductionsForGross(gross);
            if (Math.Abs(net - targetNet) <= tolerance) return decimal.Round(gross, 4);
            if (net < targetNet) low = gross; else high = gross;
        }
        throw new InvalidOperationException("Gross-up solver did not converge within the configured limit.");
    }

    /// <summary>
    /// ضريبة تصاعدية بشرائح المادة 8 متعددة الأعمدة (قانون 7 لسنة 2024):
    /// مجموعة الشرائح تُختار حسب إجمالي الوعاء التراكمي — كلما زاد الوعاء تسقط الشرائح
    /// الدنيا تدريجياً. كل شريحة تحمل حد عمودها (IncomeBandUpperLimit): يُختار أصغر عمود
    /// يغطي الوعاء؛ وإن تجاوز الوعاء كل الأعمدة يُستخدم عمود بلا حد (الأخير) أو أكبر عمود.
    /// صفوف بلا عمود إطلاقاً (السياسات القائمة) تُحسب كما قبل دون أي تغيير.
    /// ملاحظة المقياس: الاختيار على نفس مقياس الوعاء الذي تُدخل به حدود
    /// الشرائح. في السياسة التراكمية يدخل هنا الوعاء السنوي بعد معادلة
    /// المادة 10 (السنوية في CalculateCumulativeTax) لا الوعاء الشهري.
    /// </summary>
    private static decimal ProgressiveTax(decimal taxable, IReadOnlyList<PayrollTaxBracket> brackets)
    {
        if (taxable <= 0 || brackets.Count == 0) return 0m;
        var ordered = SelectBand(brackets, taxable).OrderBy(x => x.UpperLimit).ToArray();
        var due = 0m;
        var lower = 0m;
        foreach (var bracket in ordered)
        {
            if (taxable <= lower) break;
            var amount = Math.Min(taxable, bracket.UpperLimit) - lower;
            if (amount > 0) due += amount * bracket.Rate;
            lower = bracket.UpperLimit;
        }
        if (taxable > lower) due += (taxable - lower) * ordered[^1].Rate;
        return decimal.Round(due, 2, MidpointRounding.AwayFromZero);
    }

    private static IReadOnlyList<PayrollTaxBracket> SelectBand(
        IReadOnlyList<PayrollTaxBracket> brackets, decimal taxable)
    {
        var banded = brackets.Where(b => b.IncomeBandUpperLimit is not null).ToArray();
        if (banded.Length == 0) return brackets;
        var bands = banded.Select(b => b.IncomeBandUpperLimit!.Value)
            .Distinct().OrderBy(x => x).ToArray();
        foreach (var band in bands)
            if (taxable <= band)
                return banded.Where(b => b.IncomeBandUpperLimit == band).ToArray();
        var unlimited = brackets.Where(b => b.IncomeBandUpperLimit is null).ToArray();
        if (unlimited.Length > 0) return unlimited;
        return banded.Where(b => b.IncomeBandUpperLimit == bands[^1]).ToArray();
    }

    private bool ConditionMet(string? expression, IReadOnlyDictionary<string, decimal> variables)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;
        try
        {
            return _evaluator.Evaluate(expression, variables) != 0m;
        }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or DivideByZeroException)
        {
            return false;
        }
    }
}
