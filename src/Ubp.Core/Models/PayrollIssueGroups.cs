namespace Ubp.Core.Models;

/// <summary>
/// تجميع ملاحظات دورة المرتبات بالنوع (code) وتسمية التابات بعربي مقروء (0311).
/// الكود المجهول يُسمّى بنص أول ملاحظة عربية فيه بدل الكود الإنجليزي.
/// </summary>
public static class PayrollIssueGroups
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INCOME_TAX"] = "ضريبة",
        ["INCOME_TAX_CREDIT"] = "رصيد ضريبة",
        ["TAX_CREDIT_CARRIED"] = "رصيد ضريبة مرحّل",
        ["SOCIAL_INSURANCE_EMPLOYEE"] = "تأمينات اجتماعية",
        ["SOCIAL_INSURANCE_EMPLOYER"] = "تأمينات صاحب العمل",
        ["HEALTH_INSURANCE_EMPLOYEE"] = "تأمين صحي",
        ["HEALTH_INSURANCE_EMPLOYER"] = "تأمين صحي صاحب العمل",
        ["INSURABLE_BASE"] = "وعاء التأمين",
        ["LATE_DEDUCTION"] = "خصم تأخير",
        ["OVERTIME"] = "إضافي",
        ["OVERTIME_F"] = "إضافي",
        ["LOAN_OUTSTANDING"] = "سلفة قائمة",
        ["LEAVE_PAYMENT"] = "بدل إجازات",
        ["GRATUITY"] = "مكافأة",
        ["NET_ROUNDING"] = "تقريب الصافي",
        ["SETTLEMENT_CLAIM"] = "تسوية مطالبة",
        ["PAYROLL_NEGATIVE_NET_EXCLUDED"] = "صافي سالب",
        ["PAYROLL_SOURCE_PROVIDER_MISSING"] = "مصدر بيانات ناقص",
        ["PAYROLL_SOURCE_PROVIDER_DUPLICATE"] = "مصدر بيانات مكرر",
        ["PAYROLL_SOURCE_PROVIDER_DISABLED"] = "مصدر بيانات موقوف",
        ["PAYROLL_SOURCE_RULE_NOT_APPLIED"] = "قاعدة لم تُطبَّق",
        ["PAYROLL_SOURCE_AGGREGATION_UNKNOWN"] = "تجميع مصدر غير معروف",
        ["PAYROLL_SOURCE_SNAPSHOT_FAILED"] = "لقطة مصدر فاشلة",
        ["PAYROLL_ITEM_CATEGORY_UNKNOWN"] = "تصنيف بند غير معروف",
        ["PAYROLL_EMPLOYEE_NO_BRANCH"] = "موظف بلا فرع",
        ["PAYROLL_EMPLOYEE_INACTIVE"] = "موظف غير نشط",
        ["PAYROLL_SHIFT_OPEN"] = "شفت مفتوح",
        ["ZERO_PAY_WITH_ACTIVITY"] = "صفر راتب مع نشاط",
        ["ABNORMAL_DAY_HOURS"] = "ساعات يوم غير طبيعية",
        ["NET_CHANGE_VS_PREVIOUS"] = "فرق الصافي عن السابق",
        ["EXECUTED_SESSION_WITHOUT_COMMISSION"] = "تنفيذ بلا عمولة"
    };

    /// <summary>اسم التاب: تعريب معروف للكود، وإلا نص أول ملاحظة عربية فيه.</summary>
    public static string Label(string code, IReadOnlyList<PayrollRunIssue> issues)
    {
        if (Labels.TryGetValue(code, out var label)) return label;
        var first = issues.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Message))?.Message;
        return string.IsNullOrWhiteSpace(first) ? code : first!;
    }

    /// <summary>
    /// الملاحظات مجمّعة بالنوع بترتيب ثابت (الأنواع مرتبة بالاسم العربي) —
    /// كل مجموعة تاب واحد، وبلا تكرار ولا فقدان لأي ملاحظة.
    /// </summary>
    public static IReadOnlyList<PayrollIssueGroup> Group(IReadOnlyList<PayrollRunIssue> issues) =>
        issues
            .GroupBy(issue => issue.Code, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PayrollIssueGroup
            {
                Code = group.Key,
                Label = Label(group.Key, group.ToList()),
                Issues = group.ToList()
            })
            .OrderBy(group => group.Label, StringComparer.CurrentCulture)
            .ToList();
}

/// <summary>تاب ملاحظات: النوع واسمه العربي وملاحظاته.</summary>
public sealed class PayrollIssueGroup
{
    public string Code { get; set; } = "";
    public string Label { get; set; } = "";
    public IReadOnlyList<PayrollRunIssue> Issues { get; set; } = Array.Empty<PayrollRunIssue>();
    public int Total => Issues.Count;
    public int Open => Issues.Count(issue => !issue.IsClosed);
    public int Closed => Issues.Count(issue => issue.IsClosed);
}
