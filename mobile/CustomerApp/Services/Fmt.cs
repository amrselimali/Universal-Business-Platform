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
}
