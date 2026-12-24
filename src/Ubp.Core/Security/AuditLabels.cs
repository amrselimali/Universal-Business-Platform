namespace Ubp.Core.Security;

/// <summary>
/// أسماء حركات سجل الأنشطة بلغة التطبيق — لا أكواد جداول ولا أفعال خام
/// على الشاشة. أي جدول جديد غير معروف يظهر باسمه مقروءاً بدل الكود،
/// وفلتر الجداول يجمع المعروف هنا مع ما هو موجود فعلاً في السجل.
/// </summary>
public static partial class AuditLabels
{
    private static readonly Dictionary<string, (string Ar, string En)> Actions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["INSERT"] = ("إضافة", "Added"),
            ["UPDATE"] = ("تعديل", "Edited"),
            ["DELETE"] = ("حذف أو إلغاء", "Deleted or cancelled"),
            ["LOGIN"] = ("تسجيل دخول", "Signed in"),
            ["LOGOUT"] = ("تسجيل خروج", "Signed out"),
            ["LOGIN_FAILED"] = ("محاولة دخول فاشلة", "Failed sign-in"),
            ["PERMISSION_CHANGE"] = ("تغيير صلاحيات", "Permissions changed"),
            ["PASSWORD_RESET"] = ("إعادة تعيين كلمة المرور", "Password reset"),
            ["MIGRATION"] = ("تحديث قاعدة البيانات", "Database update"),
            ["EXPORT"] = ("تصدير", "Exported"),
        };

    public static IReadOnlyList<string> KnownActions { get; } =
        Actions.Keys.OrderBy(a => a).ToList();

    public static string Action(string? action, string language) =>
        action is not null && Actions.TryGetValue(action, out var label)
            ? (language == "en" ? label.En : label.Ar)
            : Humanize(action);

    public static string Table(string? table, string language) =>
        table is not null && Tables.TryGetValue(table, out var label)
            ? (language == "en" ? label.En : label.Ar)
            : Humanize(table);

    /// <summary>جملة الحركة كاملة: «تعديل — سندات القبض والصرف».</summary>
    public static string Movement(string? action, string? table, string language) =>
        $"{Action(action, language)} — {Table(table, language)}";

    public static string Field(string? field, string language) =>
        language != "en" && field is not null
        && Fields.TryGetValue(field, out var label)
            ? label
            : Humanize(field);

    private static string Humanize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "—";
        var words = code.Replace('_', ' ').Trim();
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static readonly Dictionary<string, string> Fields =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "المعرف", ["code"] = "الكود", ["name"] = "الاسم",
            ["name_ar"] = "الاسم بالعربية", ["name_en"] = "الاسم بالإنجليزية",
            ["username"] = "اسم الدخول", ["is_active"] = "نشط",
            ["status"] = "الحالة", ["amount"] = "المبلغ",
            ["total_amount"] = "الإجمالي", ["quantity"] = "الكمية",
            ["unit_price"] = "سعر الوحدة", ["price"] = "السعر",
            ["doc_no"] = "رقم المستند", ["document_no"] = "رقم المستند",
            ["number"] = "الرقم", ["date"] = "التاريخ",
            ["doc_date"] = "تاريخ المستند", ["booking_date"] = "تاريخ الحجز",
            ["branch_id"] = "الفرع", ["customer_id"] = "العميل",
            ["supplier_id"] = "المورد", ["employee_id"] = "الموظف",
            ["user_id"] = "المستخدم", ["item_id"] = "الصنف",
            ["warehouse_id"] = "المخزن", ["treasury_id"] = "الخزينة",
            ["account_id"] = "الحساب", ["shift_id"] = "الشفت",
            ["booking_id"] = "الحجز", ["notes"] = "ملاحظات",
            ["description"] = "البيان", ["phone"] = "الهاتف",
            ["email"] = "البريد الإلكتروني", ["address"] = "العنوان",
            ["is_admin"] = "مدير", ["is_super_admin"] = "مدير عام",
            ["fee_total"] = "عمولة العميل",
            ["provider_fee_total"] = "عمولة مزود الخدمة",
            ["paid_amount"] = "المسدد", ["due_amount"] = "المستحق",
            ["balance"] = "الرصيد", ["discount"] = "الخصم",
            ["tax_amount"] = "الضريبة", ["created_at"] = "وقت الإنشاء",
            ["updated_at"] = "وقت التعديل", ["opened_at"] = "وقت الفتح",
            ["closed_at"] = "وقت الإقفال", ["counted_cash"] = "النقد المعدود",
            ["expected_cash"] = "النقد المتوقع", ["variance"] = "الفرق",
            ["salary"] = "الراتب", ["net_amount"] = "الصافي",
            ["gross_amount"] = "الإجمالي قبل الخصم",
            ["action"] = "الإجراء", ["screen"] = "الشاشة",
            ["permission"] = "الصلاحية", ["role_id"] = "الدور",
            ["value"] = "القيمة", ["old_value"] = "القيمة القديمة",
            ["new_value"] = "القيمة الجديدة", ["reason"] = "السبب",
            ["type"] = "النوع", ["category_id"] = "التصنيف",
            ["currency_id"] = "العملة", ["rate"] = "النسبة",
            ["percent"] = "النسبة المئوية", ["from_date"] = "من تاريخ",
            ["to_date"] = "إلى تاريخ", ["start_date"] = "تاريخ البدء",
            ["end_date"] = "تاريخ الانتهاء",
        };
}
