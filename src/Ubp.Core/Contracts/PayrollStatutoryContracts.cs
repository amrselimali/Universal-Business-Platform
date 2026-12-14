using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Core.Contracts;

/// <summary>واجهة المحركات القانونية (ضريبة/تأمين) — عقد في Core.</summary>
/// <summary>
/// قراءة وكتابة إعدادات الضريبة والتأمينات والتأمين الصحي والـ Gross-up
/// (payroll_tax_policies/brackets/exemptions/balances/transactions،
/// payroll_tax_treatments، payroll_insurance_statuses،
/// payroll_comprehensive_health_statuses،
/// payroll_insurance_policies/balances/transactions، payroll_health_insurance_rules،
/// payroll_gross_up_policies).
/// </summary>
public interface IPayrollStatutoryRepository
{
    Task<Guid> GetCompanyIdAsync(CancellationToken ct = default);

    Task<PayrollTaxPolicy?> GetTaxPolicyAsync(DateOnly asOf, CancellationToken ct = default);
    /// <summary>سياسة ضريبية بكودها السارية في التاريخ (سياسة معاملة موظف).</summary>
    Task<PayrollTaxPolicy?> GetTaxPolicyByCodeAsync(string code, DateOnly asOf,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollTaxBracket>> ListTaxBracketsAsync(Guid policyId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollTaxExemption>> ListTaxExemptionsAsync(DateOnly asOf, CancellationToken ct = default);
    /// <summary>كل الإعفاءات بلا فلترة (نشطة وغير نشطة، سارية ومنتهية) — لجدول إدارة الإعفاءات.</summary>
    Task<IReadOnlyList<PayrollTaxExemption>> ListTaxExemptionsAsync(CancellationToken ct = default);
    Task<PayrollTaxExemption> CreateTaxExemptionAsync(PayrollTaxExemption exemption,
        CancellationToken ct = default);
    Task UpdateTaxExemptionAsync(PayrollTaxExemption exemption, CancellationToken ct = default);
    /// <summary>معادلة الوعاء الضريبي لسياسة (0264) بالترتيب المخزن — فارغة إن لم تُعرَّف بعد.</summary>
    Task<IReadOnlyList<PayrollTaxBaseComponent>> GetTaxBaseComponentsAsync(string policyCode,
        CancellationToken ct = default);
    /// <summary>حفظ معادلة الوعاء الضريبي كاملة لسياسة (استبدال صفوف المعادلة الخاصة بها فقط).</summary>
    Task SaveTaxBaseComponentsAsync(string policyCode,
        IReadOnlyList<PayrollTaxBaseComponent> components, CancellationToken ct = default);
    /// <summary>شرائح التأمين المتدرجة لسياسة (0126) — فارغة إن لم تُعرَّف بعد؛ النشطة فقط إلا عند الطلب.</summary>
    Task<IReadOnlyList<PayrollInsuranceBracket>> ListInsuranceBracketsAsync(Guid policyId,
        CancellationToken ct = default, bool includeInactive = false);
    /// <summary>إنشاء شريحة تأمين متدرجة لسياسة (0267) — الحد الأعلى NULL = شريحة مفتوحة.</summary>
    Task<PayrollInsuranceBracket> CreateInsuranceBracketAsync(PayrollInsuranceBracket bracket,
        CancellationToken ct = default);
    /// <summary>تحديث شريحة تأمين متدرجة (بما فيها التعطيل/التفعيل عبر IsActive) — بلا حذف.</summary>
    Task UpdateInsuranceBracketAsync(PayrollInsuranceBracket bracket,
        CancellationToken ct = default);
    /// <summary>علم تقريب الوعاء لسياسة بالمعرف (لإثراء سياسات المعاملات).</summary>
    Task<bool> GetTaxPolicyRoundDownTo10Async(Guid policyId, CancellationToken ct = default);
    /// <summary>تمييز صف إعفاء كإعفاء شخصي (أو إلغاء التمييز) — بلا حذف.</summary>
    Task SetTaxExemptionPersonalAsync(Guid exemptionId, bool isPersonal, CancellationToken ct = default);
    /// <summary>الرصيد التراكمي — يُحلّ بالرقم القومي (0269) عند تمريره فيشترك سجلا نفس الشخص في رصيد واحد؛ وبلا رقم قومي يبقى الحلّ بمعرّف السجل.</summary>
    Task<PayrollTaxBalance?> GetTaxBalanceAsync(Guid employeeId, Guid taxPeriodId, string scopeType,
        Guid? branchId, Guid? policyId = null, Guid? treatmentId = null, string? nationalId = null,
        CancellationToken ct = default);
    Task<PayrollTaxBalance> SaveTaxBalanceAsync(PayrollTaxBalance balance, CancellationToken ct = default);
    Task ReplaceTaxTransactionsAsync(Guid runId, Guid employeeId, Guid taxPeriodId, string scopeType,
        Guid? branchId, decimal taxableIncome, decimal taxDue, decimal taxWithheld,
        string? taxYearCode = null, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, CancellationToken ct = default);
    /// <summary>excludeRunId يستبعد حركات دورة بعينها من التراكمي (إعادة حسابها)
    /// دون حذفها — الحذف يحدث ذرياً داخل ReplaceTaxTransactions عند نجاح الحساب.</summary>
    Task<(decimal Taxable, decimal Due, decimal Withheld)> GetTaxYearToDateAsync(Guid employeeId,
        Guid taxPeriodId, string scopeType, Guid? branchId, Guid? policyId = null,
        Guid? treatmentId = null, string? nationalId = null, Guid? excludeRunId = null,
        CancellationToken ct = default);
    /// <summary>مجموع حركات السنة الضريبية للموظف عبر كل النطاقات والفروع — أساس CARRY_FORWARD.</summary>
    Task<(decimal Taxable, decimal Withheld)> GetTaxYearToDateAcrossScopesAsync(Guid employeeId,
        Guid taxPeriodId, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, Guid? excludeRunId = null, CancellationToken ct = default);
    /// <summary>كل أرصدة الموظف في السنة الضريبية (كل النطاقات والفروع) — لمصدر رصيد النقل.</summary>
    Task<IReadOnlyList<PayrollTaxBalance>> ListTaxBalancesForYearAsync(Guid employeeId,
        Guid taxPeriodId, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, CancellationToken ct = default);
    /// <summary>
    /// أرصدة الضريبة التراكمية للفترة الضريبية (سنوية بعد توحيد الفترة على السنة):
    /// صف لكل (موظف + نطاق + سياسة + معاملة) — أساس التسوية الضريبية السنوية.
    /// فلتر الفرع على فرع الموظف نفسه.
    /// </summary>
    Task<IReadOnlyList<PayrollTaxBalance>> ListTaxBalancesForPeriodAsync(Guid taxPeriodId,
        Guid? branchId, CancellationToken ct = default);
    Task<string?> GetBranchCodeAsync(Guid branchId, CancellationToken ct = default);

    /// <summary>معاملة ضريبية بكودها (أي حالة نشاط) — null تعني الكود غير موجود إطلاقاً.</summary>
    Task<PayrollTaxTreatment?> GetTaxTreatmentAsync(string code, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollTaxTreatment>> ListTaxTreatmentsAsync(bool includeInactive = false,
        CancellationToken ct = default);
    Task<Guid> SaveTaxTreatmentAsync(PayrollTaxTreatment treatment, CancellationToken ct = default);
    /// <summary>عدد ملفات الموظفين التي تشير إلى كود المعاملة (لمنع الحذف — التعطيل بدلاً منه).</summary>
    Task<int> CountEmployeesByTaxTreatmentAsync(string code, CancellationToken ct = default);

    /// <summary>حالة تأمينية بكودها (أي حالة نشاط) — null تعني الكود غير موجود إطلاقاً.</summary>
    Task<PayrollInsuranceStatus?> GetInsuranceStatusAsync(string code, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollInsuranceStatus>> ListInsuranceStatusesAsync(bool includeInactive = false,
        CancellationToken ct = default);
    Task<Guid> SaveInsuranceStatusAsync(PayrollInsuranceStatus status, CancellationToken ct = default);
    Task<int> CountEmployeesByInsuranceStatusAsync(string code, CancellationToken ct = default);

    /// <summary>
    /// خضوع التأمين الصحي الشامل من جدول الحالات التأمينية؛ الكود غير الموجود يقع على
    /// الأكواد الإنجليزية القديمة (NOT_INSURED/EXEMPT/NONE/NO = غير خاضع) ثم على الخضوع.
    /// </summary>
    Task<bool> IsHealthSubjectAsync(PayrollEmployeeProfile? profile, CancellationToken ct = default);

    /// <summary>حالة تأمين صحي شامل بكودها (أي حالة نشاط) — null تعني الكود غير موجود إطلاقاً.</summary>
    Task<PayrollComprehensiveHealthStatus?> GetComprehensiveHealthStatusAsync(string code,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollComprehensiveHealthStatus>> ListComprehensiveHealthStatusesAsync(
        bool includeInactive = false, CancellationToken ct = default);
    Task<Guid> SaveComprehensiveHealthStatusAsync(PayrollComprehensiveHealthStatus status,
        CancellationToken ct = default);
    /// <summary>عدد ملفات الموظفين التي تشير إلى كود الحالة الشاملة (لمنع الحذف — التعطيل بدلاً منه).</summary>
    Task<int> CountEmployeesByComprehensiveHealthStatusAsync(string code, CancellationToken ct = default);
    /// <summary>قاعدة تأمين صحي شامل بكودها السارية في التاريخ.</summary>
    Task<PayrollHealthInsuranceRule?> GetHealthInsuranceRuleByCodeAsync(string code, DateOnly asOf,
        CancellationToken ct = default);
    /// <summary>
    /// حلّ قاعدة التأمين الصحي الشامل لموظف واحد: حالته الشاملة أولاً (غير خاضع ← بلا
    /// خصم؛ كود قاعدة ← تلك القاعدة السارية في التاريخ؛ بلا كود ← قاعدة التاريخ)،
    /// وبلا حالة شاملة يُحسب كما قبل (قاعدة التاريخ + الحالة التأمينية العامة).
    /// </summary>
    Task<(PayrollHealthInsuranceRule? Rule, bool Applicable)> ResolveEmployeeHealthAsync(
        PayrollEmployeeProfile? profile, PayrollHealthInsuranceRule? defaultRule, DateOnly asOf,
        CancellationToken ct = default);

    Task<PayrollInsurancePolicy?> GetInsurancePolicyAsync(string? branchCode, DateOnly asOf,
        CancellationToken ct = default);
    Task<PayrollHealthInsuranceRule?> GetHealthInsuranceRuleAsync(DateOnly asOf, CancellationToken ct = default);
    Task<PayrollGrossUpPolicy?> GetGrossUpPolicyAsync(CancellationToken ct = default);
    /// <summary>حفظ سياسة Gross-up (إدراج أو تحديث بكودها) — بلا حذف.</summary>
    Task<Guid> SaveGrossUpPolicyAsync(PayrollGrossUpPolicy policy, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollTaxPolicy>> ListTaxPoliciesAsync(CancellationToken ct = default);
    Task<Guid> CreateTaxPolicyAsync(PayrollTaxPolicy policy, IReadOnlyList<PayrollTaxBracket> brackets,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollInsurancePolicy>> ListInsurancePoliciesAsync(CancellationToken ct = default);
    Task<Guid> CreateInsurancePolicyAsync(PayrollInsurancePolicy policy, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollHealthInsuranceRule>> ListHealthInsuranceRulesAsync(
        CancellationToken ct = default);
    Task<Guid> CreateHealthInsuranceRuleAsync(PayrollHealthInsuranceRule rule,
        CancellationToken ct = default);

    /// <summary>إعداد نطاق التراكم الضريبي للسنة (COMPANY/BRANCH) + سياسة نقل الرصيد بين الفروع.</summary>
    Task<PayrollTaxSettings?> GetTaxSettingsAsync(Guid companyId, string taxYearCode, DateOnly asOf,
        CancellationToken ct = default);
    /// <summary>كل فترات نطاق التراكم الضريبي المحفوظة للشركة والسنة مرتبة من الأقدم — فترات النطاق (0268).</summary>
    Task<IReadOnlyList<PayrollTaxSettings>> ListTaxSettingsAsync(Guid companyId, string taxYearCode,
        CancellationToken ct = default);
    Task<Guid> SaveTaxSettingsAsync(PayrollTaxSettings settings, CancellationToken ct = default);
    /// <summary>عدد الحركات الضريبية المنشورة في نطاق فترة [from, to] — لقفل تعديل نطاق فترة بها حركات (0268).</summary>
    Task<int> CountTaxTransactionsInRangeAsync(Guid companyId, string taxYearCode, DateOnly from,
        DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollGrossUpItemRule>> ListGrossUpRulesAsync(Guid? companyId, DateOnly asOf,
        CancellationToken ct = default);
    /// <summary>��� ������� �������� ������� �� ��� (���� ��� ����� ������).</summary>
    Task<int> CountTaxTransactionsAsync(string taxYearCode, CancellationToken ct = default);
    Task ReplaceInsuranceBalancesAsync(Guid runId, Guid companyId, Guid employeeId, Guid? branchId,
        string scopeType, PayrollInsurancePolicy? socialPolicy, InsuranceContributions social,
        PayrollHealthInsuranceRule? healthRule, InsuranceContributions health,
        DateOnly cumulativeFrom, CancellationToken ct = default);
}
