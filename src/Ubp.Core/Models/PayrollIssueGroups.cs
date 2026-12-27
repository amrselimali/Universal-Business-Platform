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
        ["EXECUTED_SESSION_WITHOUT_COMMISSION"] = "تنفيذ بلا عمولة",
        // فحوصات التحقق (VAL_*) — عنوان تاب مختصر جداً لا نص الملاحظة كاملاً.
        ["VAL_EXECUTION_WITHOUT_REVENUE"] = "تنفيذ بلا إيراد",
        ["VAL_ATTENDANCE_WITHOUT_EXECUTION"] = "حضور بلا تنفيذ",
        ["VAL_EXECUTION_WITHOUT_ATTENDANCE"] = "تنفيذ بلا حضور",
        ["VAL_UNIT_PRICE_OUT_OF_RANGE"] = "سعر وحدة شاذ",
        ["VAL_SUSPECT_DEDUCTIONS"] = "خصومات مشتبهة",
        ["VAL_NET_CHANGE_VS_PREVIOUS"] = "فرق الصافي",
        ["VAL_ZERO_PAY_WITH_ACTIVITY"] = "صفر مع نشاط",
        ["VAL_ABNORMAL_DAY_HOURS"] = "ساعات شاذة",
        ["VAL_EXECUTED_SESSION_WITHOUT_COMMISSION"] = "تنفيذ بلا عمولة",
        ["VAL_TWO_COMMISSION_ITEMS_SAME_CATEGORY"] = "عمولتان مكررتان",
        ["VAL_DUPLICATE_EMPLOYEE_RECORD"] = "موظف مكرر",
        ["VAL_APPROVED_ADJUSTMENT_WITHOUT_ITEM"] = "تسوية بلا بند",
        ["VAL_ADJUSTMENT_IN_MULTIPLE_RUNS"] = "تسوية مكررة",
        ["VAL_COMMISSION_ON_UNCOLLECTED_REVENUE"] = "عمولة غير محصلة",
        ["VAL_COMMISSION_OVER_CAP"] = "عمولة فوق الحد",
        ["VAL_DUE_LOAN_INSTALLMENT_NOT_IN_RUN"] = "قسط لم يدخل",
        ["VAL_HOURLY_EMPLOYEE_MISSING_RATE_OR_HOURS"] = "أجر ساعة ناقص",
        ["VAL_RESULT_LINES_TOTAL_MISMATCH"] = "فرق مجموع البنود",
        ["VAL_UNAPPROVED_DRAFTS_AFFECTING_PAYROLL"] = "مسودات غير معتمدة",
        ["VAL_UNAPPROVED_ATTENDANCE_DAYS"] = "حضور غير معتمد",
        ["VAL_APPROVED_ADJUSTMENT_NOT_APPLIED"] = "تسوية لم تدخل",
        ["VAL_UNPOSTED_METER_UNITS"] = "وحدات غير مرحلة",
        ["VAL_EXECUTION_RULE_WITHOUT_COMMISSION_ENTRY"] = "قاعدة بلا عمولة",
        ["VAL_RECORDS_WITHOUT_COVERING_RUN"] = "سجلات بلا دورة",
        ["VAL_EXECUTED_QUANTITY_CATEGORY_OVER_LIMIT"] = "كمية تنفيذ زائدة",
        ["PAYROLL_COMMISSION_HELD_UNLISTED"] = "عمولة معلقة",
        ["PAYROLL_COMMISSION_HELD_UNCOLLECTED"] = "عمولة غير محصلة",
        ["PAYROLL_COMMISSION_OLD_HELD"] = "معلقات قديمة",
        ["PAYROLL_DUE_DEDUCTION_NOT_CALCULATED"] = "خصم مستحق",
        ["PAYROLL_RUN_SETTLEMENT_NOT_ENTERED"] = "تسوية ضمن المرتب",
        ["PAYROLL_SESSION_FEE_WITH_SALARY"] = "أجر جلسة وراتب",
        ["PAYROLL_INCOMPLETE_PUNCH"] = "بصمة ناقصة",
        ["PAYROLL_TAX_POLICY_MISSING"] = "سياسة ضريبة ناقصة",
        ["PAYROLL_INSURANCE_POLICY_MISSING"] = "سياسة تأمين ناقصة",
        ["PAYROLL_HEALTH_RULE_MISSING"] = "قاعدة صحية ناقصة",
        ["PAYROLL_SALARY_SUSPENDED"] = "راتب موقوف",
        ["PAYROLL_NET_NEGATIVE"] = "صافي سالب",
        ["PAYROLL_NO_ATTENDANCE_PERIOD"] = "بلا حضور"
    };

    /// <summary>اسم التاب مختصر جداً: تعريب معروف للكود، وإلا أول ثلاث
    /// كلمات من أول ملاحظة — لا نص الملاحظة كاملاً أبداً في عنوان الفلتر.</summary>
    public static string Label(string code, IReadOnlyList<PayrollRunIssue> issues)
    {
        if (Labels.TryGetValue(code, out var label)) return label;
        var first = issues.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Message))?.Message;
        if (string.IsNullOrWhiteSpace(first)) return code;
        var words = first!.Split(new[] { ' ', ':', '：', '،' },
            StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", words.Take(3));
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
