namespace Ubp.Core.Models;

/// <summary>سياسة ضريبة الدخل كما هي مخزنة في payroll_tax_policies (بلا تغيير في المخطط).</summary>
public sealed class PayrollTaxPolicy
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public bool Cumulative { get; set; } = true;
    /// <summary>
    /// تقريب صافي الدخل السنوي لأقرب 10 جنيهات أقل قبل الشرائح (0264) — الافتراضي لا.
    /// في السياسة غير التراكمية يُقرَّب وعاء الفترة نفسها قبل الشرائح.
    /// </summary>
    public bool RoundDownTo10 { get; set; }
    public bool IsApproved { get; set; }
    public int Version { get; set; }
    public IReadOnlyList<PayrollTaxBracket> Brackets { get; set; } = Array.Empty<PayrollTaxBracket>();
}

public sealed class PayrollTaxBracket
{
    public Guid Id { get; set; }
    public Guid PolicyId { get; set; }
    public decimal UpperLimit { get; set; }
    public decimal Rate { get; set; }
    public int BracketOrder { get; set; }
    /// <summary>
    /// عمود المادة 8 متعدد الأعمدة: الحد الأعلى لإجمالي الوعاء الذي تنتمي إليه الشريحة.
    /// NULL = الشريحة تنطبق على كل الأعمدة (سلوك الصفوف القائمة دون تغيير).
    /// </summary>
    public decimal? IncomeBandUpperLimit { get; set; }
}

/// <summary>إعفاء ضريبي (payroll_tax_exemptions): مبلغ أو نسبة أو إعفاء كامل بشرط اختياري.</summary>
public sealed class PayrollTaxExemption
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    /// <summary>amount | percentage | full</summary>
    public string ExemptionType { get; set; } = "amount";
    public decimal? Amount { get; set; }
    public decimal? Percentage { get; set; }
    /// <summary>سقف مبلغ الإعفاء (0264) — يُؤخذ الأقل بينه وبين سقف النسبة عند وجودهما.</summary>
    public decimal? CapAmount { get; set; }
    /// <summary>سقف الإعفاء كنسبة من الوعاء (0264) — مثلاً 0.15 تعني 15% من الوعاء.</summary>
    public decimal? CapPercentage { get; set; }
    public string? ConditionExpression { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>صف إعفاء شخصي — يمنعه المحرك عن معاملة «لا يستحق الإعفاء الشخصي».</summary>
    public bool IsPersonalExemption { get; set; }
}

/// <summary>
/// مكوّن واحد من معادلة الوعاء الضريبي (payroll_tax_base_components، 0264):
/// السياسة + كود المكوّن + هل هو مشمول + إشارته (+1/-1 يختارها المستخدم)
/// + ترتيب المشي عليه. لا تركيبة وعاء ثابتة في الكود — الصفوف من الشاشة.
/// </summary>
public sealed class PayrollTaxBaseComponent
{
    public string PolicyCode { get; set; } = "";
    public string ComponentCode { get; set; } = "";
    public bool IsIncluded { get; set; }
    public short Sign { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>
/// أكواد مكوّنات الوعاء الضريبي الثابتة (معرّفات فقط — القيم والإشارات من صفوف
/// المعادلة في الشاشة):
/// GROSS = إجمالي الدخل الخاضع للفترة، EMPLOYEE_INSURANCE_SHARE = حصة العامل
/// في التأمينات الاجتماعية، EXEMPTIONS = الإعفاءات غير الشخصية،
/// PERSONAL_EXEMPTION = الإعفاء الشخصي، INSURANCE_PREMIUMS = أقساط التأمين
/// (تُقرأ من مدخل المرتبات INSURANCE_PREMIUMS إن وُجد، وإلا صفر).
/// </summary>
public static class PayrollTaxBaseComponents
{
    public const string Gross = "GROSS";
    public const string EmployeeInsuranceShare = "EMPLOYEE_INSURANCE_SHARE";
    public const string Exemptions = "EXEMPTIONS";
    public const string PersonalExemption = "PERSONAL_EXEMPTION";
    public const string InsurancePremiums = "INSURANCE_PREMIUMS";

    public static bool IsKnown(string? code) => code is Gross or EmployeeInsuranceShare
        or Exemptions or PersonalExemption or InsurancePremiums;
}

/// <summary>شريحة تأمينية متدرجة (payroll_insurance_brackets، 0126): نسبة على شريحة الوعاء لطرف.</summary>
public sealed class PayrollInsuranceBracket
{
    public Guid Id { get; set; }
    public Guid PolicyId { get; set; }
    public decimal? UpperLimit { get; set; }
    public decimal? LowerLimit { get; set; }
    public decimal? Rate { get; set; }
    /// <summary>EMPLOYEE أو EMPLOYER.</summary>
    public string Side { get; set; } = "";
    public int Version { get; set; }
    /// <summary>التعطيل بدلاً من الحذف (0267) — المحرك يقرأ النشطة فقط.</summary>
    public bool IsActive { get; set; } = true;
}

/// <summary>الرصيد التراكمي للضريبة (payroll_tax_balances) — مفتاحه المنطقي الموظف + الفترة الضريبية + النطاق.</summary>
public sealed class PayrollTaxBalance
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid TaxPeriodId { get; set; }
    public Guid EmployeeId { get; set; }
    /// <summary>الرقم القومي للشخص (0269) — عند وجوده يُحلّ الرصيد به فيشترك سجلا نفس الشخص في رصيد واحد؛ NULL = تتبع لكل سجل.</summary>
    public string? NationalId { get; set; }
    public string ScopeType { get; set; } = PayrollTaxScopes.Company;
    public Guid? BranchId { get; set; }
    /// <summary>السياسة التي تراكم عليها الرصيد — NULL = الرصيد القديم قبل ربط السياسة.</summary>
    public Guid? PolicyId { get; set; }
    /// <summary>المعاملة التي تراكم عليها الرصيد — NULL = بلا معاملة (سياسة الشركة).</summary>
    public Guid? TreatmentId { get; set; }
    public decimal TaxableIncomeYtd { get; set; }
    public decimal TaxDueYtd { get; set; }
    public decimal TaxWithheldYtd { get; set; }
    public decimal CreditBalance { get; set; }
    public Guid? LastRunId { get; set; }
    public int RowVersion { get; set; }
}

public static class PayrollTaxScopes
{
    public const string Company = "COMPANY";
    public const string Branch = "BRANCH";

    public static bool IsValid(string? value) =>
        string.Equals(value, Company, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, Branch, StringComparison.OrdinalIgnoreCase);
}

/// <summary>سياسة التأمينات الاجتماعية (payroll_insurance_policies) — لكل فرع كود مستقل عند الحاجة.</summary>
public sealed class PayrollInsurancePolicy
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public decimal? MinimumBasis { get; set; }
    public decimal? MaximumBasis { get; set; }
    public decimal EmployeeRate { get; set; }
    public decimal EmployerRate { get; set; }
    public bool IsApproved { get; set; }
    public int Version { get; set; }
}

/// <summary>قاعدة التأمين الصحي الشامل: الوعاء معادلة نصية تُقيَّم بمقيّم المعادلات الآمن.</summary>
public sealed class PayrollHealthInsuranceRule
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public string BasisExpression { get; set; } = "GROSS";
    public decimal EmployeeRate { get; set; }
    public decimal EmployerRate { get; set; }
    public bool IsApproved { get; set; }
}

public sealed class PayrollGrossUpPolicy
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string SolverCode { get; set; } = "bisection";
    public decimal Tolerance { get; set; } = 0.0001m;
    public int MaxIterations { get; set; } = 100;
    public bool IsApproved { get; set; }
}

/// <summary>ناتج محرك الضريبة التراكمي مع تفصيل الإعفاءات والرصيد المرحّل.</summary>
public sealed class PayrollTaxComputation
{
    public decimal TaxableIncome { get; init; }
    public decimal ExemptAmount { get; init; }
    public decimal CumulativeDue { get; init; }
    public decimal PreviouslyWithheld { get; init; }
    public decimal CurrentDue { get; init; }
    public decimal CreditBalance { get; init; }
    /// <summary>الوعاء السنوي بعد السنوية (× 360 ÷ أيام العمل) وقبل الشرائح — 0 في غير التراكمي.</summary>
    public decimal AnnualizedBase { get; init; }
    /// <summary>أيام العمل منذ بداية السنة الضريبية حتى نهاية الفترة الحالية (30/360) — 0 عند غيابها.</summary>
    public int DaysWorkedYtd { get; init; }
    public IReadOnlyList<string> AppliedExemptions { get; init; } = Array.Empty<string>();
}

/// <summary>حل Net-to-Gross: يعيد الإجمالي المطلوب لتحقيق صافٍ مستهدف مع سبب الفشل إن وجد.</summary>
public sealed class NetToGrossSolution
{
    public bool Converged { get; init; }
    public decimal Gross { get; init; }
    public decimal AchievedNet { get; init; }
    public decimal Difference { get; init; }
    public int Iterations { get; init; }
    public string? Reason { get; init; }
}

public static class PayrollLineKinds
{
    public const string Earning = "earning";
    public const string Deduction = "deduction";
    public const string Employer = "employer";
    public const string Tax = "tax";
    public const string Insurance = "insurance";
    public const string HealthInsurance = "health_insurance";
    public const string Informational = "info";
}

/// <summary>سطر واحد في نتيجة الحساب مع تفسير المصدر (المصدر/المعادلة/الإصدار).</summary>
public sealed class PayrollCalculationLine
{
    public string Code { get; init; } = "";
    public string NameAr { get; init; } = "";
    public string Kind { get; init; } = PayrollLineKinds.Earning;
    public decimal Amount { get; init; }
    /// <summary>ما دخل مبلغ البند فعلاً من تسوياته اليدوية (بعد الحدود) —
    /// صفر مع تسوية موجودة يعني لم تدخل فلا تُعلَّم محسوبة.</summary>
    public decimal AdjustmentApplied { get; init; }
    public decimal TaxableAmount { get; init; }
    public decimal InsurableAmount { get; init; }
    public decimal CostAmount { get; init; }
    public string? FormulaCode { get; init; }
    public string? SourceKey { get; init; }
    public string? Explanation { get; init; }
}

/// <summary>مدخلات حساب موظف واحد (تُستخدم في التشغيل وفي المحاكاة دون أي كتابة).</summary>
public sealed class PayrollEmployeeCalculationInput
{
    public Guid EmployeeId { get; init; }
    public string EmployeeName { get; init; } = "";
    public Guid? BranchId { get; init; }
    public string CurrencyCode { get; init; } = "EGP";
    public DateOnly PeriodFrom { get; init; }
    public DateOnly PeriodTo { get; init; }
    public DateOnly AsOfDate { get; init; }
    public string CalculationVersion { get; init; } = "";

    public decimal ContractGross { get; init; }
    public decimal? ContractInsurable { get; init; }
    /// <summary>
    /// مجموع البنود الثابتة المفعّلة الخاضعة للتأمين (منسَّباً) — قيمة متغير
    /// INSURABLE الذي تُحسب منه بنود النسبة بأساس «الراتب التأميني» والمعادلات.
    /// null تعني لا أساس بنود يدوية (مسار عقد/Gross-up) فيقع المتغير على
    /// ContractInsurable ثم ContractGross كما قبل. لا يغيّر وعاء التأمينات
    /// الاجتماعي نفسه (مجموع سطور البنود الخاضعة للتأمين في الحاسبة).
    /// </summary>
    public decimal? InsurableFixedAmount { get; init; }
    public bool SalarySuspended { get; init; }
    public string? TaxTreatmentCode { get; init; }
    public string? InsuranceStatusCode { get; init; }
    public string? NationalityCode { get; init; }
    public int NonWorkingWives { get; init; }
    public int Dependents { get; init; }
    public bool HealthInsuranceApplicable { get; init; }

    /// <summary>خضوع الشركة لضريبة المرتبات (0268) — عند الإطفاء تحسب الضريبة صفراً وبلا رفض لغياب معادلة الوعاء. الافتراضي خاضعة.</summary>
    public bool SubjectToPayrollTax { get; init; } = true;
    /// <summary>خضوع الشركة للتأمينات الاجتماعية (0268) — عند الإطفاء تحسب حصتا التأمين صفراً. الافتراضي خاضعة.</summary>
    public bool SubjectToSocialInsurance { get; init; } = true;
    /// <summary>خضوع الشركة للتأمين الصحي (0268) — عند الإطفاء تحسب حصتا الصحة صفراً. الافتراضي خاضعة.</summary>
    public bool SubjectToHealthInsurance { get; init; } = true;

    /// <summary>معاملة الموظف الضريبية المحلولة (null = سياسة الشركة السارية كما قبل).</summary>
    public PayrollTaxTreatment? TaxTreatment { get; init; }

    public IReadOnlyCollection<PayrollItem> Items { get; init; } = Array.Empty<PayrollItem>();
    public IReadOnlyCollection<PayrollItemVersion> Versions { get; init; } = Array.Empty<PayrollItemVersion>();
    public IReadOnlyCollection<PayrollFormula> Formulas { get; init; } = Array.Empty<PayrollFormula>();
    public IReadOnlyDictionary<string, decimal> Inputs { get; init; } = new Dictionary<string, decimal>();
    /// <summary>مجموع التسويات اليدوية المعتمدة لكل بند بإشارتها (بكود البند) —
    /// تُجمع فوق نتيجة بند المعادلة/النسبة فيؤثر التسجيل في البند المحمّل عليه.</summary>
    public IReadOnlyDictionary<string, decimal> ItemAdjustments { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    /// <summary>مبالغ تسويات موجبة غير خاضعة للضريبة لكل بند (بكود البند) — تُخصم من الوعاء الضريبي للسطر.</summary>
    public IReadOnlyDictionary<string, decimal> NonTaxableAdjustments { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    /// <summary>مبالغ تسويات موجبة غير خاضعة للتأمين لكل بند (بكود البند) — تُخصم من الوعاء التأميني للسطر.</summary>
    public IReadOnlyDictionary<string, decimal> NonInsurableAdjustments { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

    public PayrollTaxPolicy? TaxPolicy { get; init; }
    public IReadOnlyCollection<PayrollTaxExemption> TaxExemptions { get; init; } = Array.Empty<PayrollTaxExemption>();
    /// <summary>
    /// معادلة الوعاء الضريبي المحملة للسياسة (صفوف payroll_tax_base_components).
    /// null = المتصل لم يحمّل المعادلة (مسار قديم/تجريبي — تركيبة الإعفاءات كما قبل)؛
    /// قائمة فارغة مع سياسة = السياسة بلا معادلة ← يرفض المحرك الحساب بخطأ صريح.
    /// </summary>
    public IReadOnlyList<PayrollTaxBaseComponent>? TaxBaseComponents { get; init; }
    /// <summary>أيام العمل منذ بداية السنة الضريبية حتى نهاية الفترة (30/360) — 0 تعني اشتقاقها من الفترة (بافتراض التعيين قبل بداية السنة).</summary>
    public int DaysWorkedYtd { get; init; }
    public decimal TaxableIncomeYtd { get; init; }
    public decimal TaxWithheldYtd { get; init; }
    public decimal TaxCreditBalance { get; init; }

    public PayrollInsurancePolicy? InsurancePolicy { get; init; }
    /// <summary>شرائح التأمين المتدرجة المحملة للسياسة — null أو فارغة = نسبتا السياسة كما قبل.</summary>
    public IReadOnlyList<PayrollInsuranceBracket>? InsuranceBrackets { get; init; }
    public PayrollHealthInsuranceRule? HealthRule { get; init; }
    public decimal EmployerBorneAmount { get; init; }
    /// <summary>
    /// خطوة تقريب صرف الصافي المضبوطة من الشاشة (0294): يُقرَّب صافي
    /// الموظف لأقرب مضاعف لها عند الحساب فيكون هو مبلغ الصرف والقيود،
    /// مع سطر فرق تقريب يوازن الإجمالي والخصومات والصافي.
    /// صفر (الافتراضي) = بلا تقريب كما قبل.
    /// </summary>
    public decimal NetRoundingStep { get; init; }
    /// <summary>قواعد تحمّل الشركة لكل بند (Gross-up) — مفتاحها معرف بند المرتب.</summary>
    public IReadOnlyDictionary<Guid, PayrollGrossUpItemRule>? GrossUpRules { get; init; }
}

/// <summary>نتيجة حساب موظف واحد قابلة للتفسير سطراً بسطر.</summary>
public sealed class PayrollCalculationBreakdown
{
    public Guid EmployeeId { get; init; }
    public string CurrencyCode { get; init; } = "";
    public decimal GrossAmount { get; init; }
    public decimal DeductionsAmount { get; init; }
    public decimal NetAmount { get; init; }
    public decimal EmployerCost { get; init; }

    public decimal TaxableIncome { get; init; }
    /// <summary>
    /// وعاء الفترة الذي حُسبت عليه الضريبة فعلاً (PayrollTaxComputation.TaxableIncome):
    /// بعد معادلة الوعاء والإعفاءات — يساوي TaxableIncome عندما لا تستبعد المعادلة شيئاً،
    /// وأقل منه عندما تستبعد (مثلاً حصة تأمين الموظف والإعفاء الشخصي). هو ما يتراكم
    /// في TaxableIncomeYtd، وما يجب أن تسجله حركة TAXABLE حتى يتفق مجموع الحركات مع الرصيد.
    /// </summary>
    public decimal TaxFormulaBase { get; init; }
    public decimal TaxExemptAmount { get; init; }
    public decimal TaxableIncomeYtd { get; init; }
    public decimal TaxCumulativeDue { get; init; }
    public decimal TaxPreviouslyWithheld { get; init; }
    public decimal TaxCurrent { get; init; }
    public decimal TaxCreditBalance { get; init; }

    public decimal InsurableBase { get; init; }
    public decimal HealthInsuranceBasis { get; init; }
    public decimal EmployeeInsurance { get; init; }
    public decimal EmployerInsurance { get; init; }
    public decimal EmployeeHealthInsurance { get; init; }
    public decimal EmployerHealthInsurance { get; init; }

    public string? TaxPolicyCode { get; init; }
    public string? TaxTreatmentCode { get; init; }
    public string? InsurancePolicyCode { get; init; }
    public string? HealthRuleCode { get; init; }
    public IReadOnlyList<PayrollCalculationLine> Lines { get; init; } = Array.Empty<PayrollCalculationLine>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}
