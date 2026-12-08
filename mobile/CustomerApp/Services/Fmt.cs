using System.Globalization;

namespace CustomerApp.Services;

/// <summary>تنسيق الأرقام والتواريخ بالعربي المصري للعرض.</summary>
public static class Fmt
{
    public static readonly CultureInfo Ar = CultureInfo.GetCultureInfo("ar-EG");

    public static string Money(decimal value) => value.ToString("#,0.##", CultureInfo.InvariantCulture) + " ج";
    public static string Qty(decimal value) => value.ToString("#,0.##", CultureInfo.InvariantCulture);

    public static string Status(string status, bool upcoming) => status switch
    {
        "requested" => "طلب — في انتظار التأكيد",
        "cancelled" => "ملغي",
        "done" or "completed" => "تم",
        _ => upcoming ? "مؤكد" : "سابق"
    };

    public static string Tier(string? tier) => tier switch
    {
        "silver" => "فضي", "gold" => "ذهبي", "platinum" => "بلاتيني", _ => "عضوة"
    };

    public static string RequestStatus(string status) => status switch
    {
        "pending" => "مستني رد العيادة", "confirmed" => "اتأكد", "rejected" => "اترفض",
        "cancelled" => "اتلغى", _ => status
    };

    /// <summary>الوقت الباقي بصيغة قصيرة: «2 يوم 5 ساعة» أو «3 ساعة 10 دقيقة».</summary>
    public static string Remaining(DateTimeOffset end)
    {
        var left = end - DateTimeOffset.Now;
        if (left <= TimeSpan.Zero) return "خلص";
        return left.TotalDays >= 1 ? $"{(int)left.TotalDays} يوم {left.Hours} ساعة"
            : $"{left.Hours} ساعة {left.Minutes} دقيقة";
    }
}
