namespace Ubp.Core.Models;

/// <summary>
/// عرض تفاصيل بنود نتيجة الدورة داخل النتائج: تصنيف كل سطر استحقاقاً أو
/// خصماً أو معلوماتياً، ومفتاح ترجمة اسم السطور النظامية التي ليست بنود
/// مرتبات (أساسي/ضريبة/تأمينات/أوعية). عرض فقط — لا حساب يتغير؛ طبيعة
/// بند المرتبات القائمة (addition/deduction) هي المرجع حيث وُجدت.
/// </summary>
public static class PayrollResultDetailDisplay
{
    public const string Earning = "earning";
    public const string Deduction = "deduction";
    public const string Info = "info";

    private static readonly HashSet<string> DeductionCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SOCIAL_INSURANCE_EMPLOYEE", "HEALTH_INSURANCE_EMPLOYEE", "INCOME_TAX"
    };

    private static readonly HashSet<string> EarningCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BASIC", "INCOME_TAX_CREDIT", "NET_ROUNDING"
    };

    private static readonly HashSet<string> InfoCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SOCIAL_INSURANCE_EMPLOYER", "HEALTH_INSURANCE_EMPLOYER",
        "EMPLOYER_COST", "TAX_CREDIT_CARRIED",
        "INSURABLE_BASE", "HEALTH_INSURANCE_BASE"
    };

    /// <summary>
    /// سطور أسس معلوماتية تُخفى من قسيمة الموظف (شاشة التقارير وصفحة
    /// الطباعة/PDF وتصدير القسيمة): قيمتها هي الإجمالي/الوعاء كله فيظنها
    /// الموظف بنداً مستحقاً. تبقى في الحساب وفي تفصيل النتيجة حيث تلزم،
    /// ولا يتغير أي مبلغ أو صافي بإخفائها من القسيمة.
    /// </summary>
    private static readonly HashSet<string> PayslipHiddenCodes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "EMPLOYER_COST", "HEALTH_INSURANCE_BASE"
        };

    /// <summary>هل يُخفى هذا السطر من قسيمة الموظف؟</summary>
    public static bool IsHiddenFromPayslip(string? itemCode) =>
        itemCode is not null && PayslipHiddenCodes.Contains(itemCode);

    /// <summary>سطور القسيمة المعروضة للموظف بعد إخفاء الأسس المعلوماتية.</summary>
    public static IReadOnlyList<PayrollPayslipRow> FilterPayslipLines(
        IEnumerable<PayrollPayslipRow> lines) =>
        lines.Where(line => !IsHiddenFromPayslip(line.ItemCode)).ToList();

    /// <summary>تصنيف سطر التفصيل للعرض: استحقاق/خصم/معلوماتي.</summary>
    public static string KindOf(PayrollResultDetail detail)
    {
        // بند لا يؤثر في الصافي = معلوماتي مهما كانت طبيعته (0293).
        if (detail.ItemAffectsNetSalary == false) return Info;
        if (string.Equals(detail.ItemNature, PayrollItemNatures.Deduction,
                StringComparison.OrdinalIgnoreCase))
            return Deduction;
        if (string.Equals(detail.ItemNature, PayrollItemNatures.Addition,
                StringComparison.OrdinalIgnoreCase))
            return Earning;
        if (DeductionCodes.Contains(detail.ItemCode)) return Deduction;
        if (EarningCodes.Contains(detail.ItemCode)) return Earning;
        if (InfoCodes.Contains(detail.ItemCode)) return Info;
        // سطر بلا بند وبلا كود معروف: إشارته تحسم عرضه.
        return detail.Amount < 0 ? Deduction : Earning;
    }

    /// <summary>
    /// مفتاح ترجمة اسم سطر نظامي بلا بند مرتبات، أو null فيُعرض اسم البند
    /// القائم (عربي/إنجليزي) ثم الكود.
    /// </summary>
    public static string? NameKey(string itemCode) => itemCode.ToUpperInvariant() switch
    {
        "BASIC" => "payroll.runs.detail_basic",
        "NET_ROUNDING" => "payroll.runs.detail_net_rounding",
        "SOCIAL_INSURANCE_EMPLOYEE" => "payroll.runs.detail_social_employee",
        "SOCIAL_INSURANCE_EMPLOYER" => "payroll.runs.detail_social_employer",
        "HEALTH_INSURANCE_EMPLOYEE" => "payroll.runs.detail_health_employee",
        "HEALTH_INSURANCE_EMPLOYER" => "payroll.runs.detail_health_employer",
        "INCOME_TAX" => "payroll.runs.detail_income_tax",
        "INCOME_TAX_CREDIT" => "payroll.runs.detail_income_tax_credit",
        "EMPLOYER_COST" => "payroll.runs.detail_employer_cost",
        "TAX_CREDIT_CARRIED" => "payroll.runs.detail_tax_credit_carried",
        "INSURABLE_BASE" => "payroll.runs.detail_insurable_base",
        "HEALTH_INSURANCE_BASE" => "payroll.runs.detail_health_base",
        _ => null
    };
}
