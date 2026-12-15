namespace Ubp.Core.Models;

/// <summary>
/// سطر مصدر فعلي لتفصيل رقم في نتائج دورة المرتبات: يوم حضور، عملية
/// عمولة، قسط سلفة/جزاء، مكوّن تحصيل، شريحة ضريبة/تأمين… يُقرأ من مصدره
/// لفترة متغيرات الدورة وفرعها عند الضغط على الرقم — عرض فقط بلا أي حساب
/// جديد للمرتب. السطر المعلوماتي (IsInfo) يظهر ولا يدخل مجموع التفصيل
/// (وعاء، نسبة، عملية معلّقة لم تدخل الرقم…). النصان عربي/إنجليزي معاً
/// حتى لا يظهر فراغ في أي لغة.
/// </summary>
public sealed class PayrollAmountDetailLine
{
    public DateOnly? Date { get; init; }
    public string TitleAr { get; init; } = "";
    public string TitleEn { get; init; } = "";
    public string InfoAr { get; init; } = "";
    public string InfoEn { get; init; } = "";
    public decimal Amount { get; init; }
    public bool IsInfo { get; init; }
}

