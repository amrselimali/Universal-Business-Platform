namespace Ubp.Core.Models;

/// <summary>
/// خلايا شاشة إضافة عميل القابلة للإظهار/الإخفاء من الإعدادات (0344).
/// تُحفظ المخفية فقط، فالفارغ يعني كل الخلايا ظاهرة. الخلايا الإلزامية لحفظ
/// العميل لا تُخفى أبداً حتى لو وصلت في القيمة المحفوظة.
/// </summary>
public static class CustomerDialogFieldRules
{
    public static readonly IReadOnlySet<string> Mandatory = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
        { "category", "name_ar", "phone", "whatsapp" };

    public static HashSet<string> ParseHidden(string? hidden) =>
        (hidden ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsVisible(string? hidden, string key, bool required = false) =>
        required || Mandatory.Contains(key) || !ParseHidden(hidden).Contains(key);

    /// <summary>ينقّي القيمة المحفوظة من الخلايا الإلزامية والتكرار.</summary>
    public static string Normalize(string? hidden) => string.Join(",",
        ParseHidden(hidden).Where(k => !Mandatory.Contains(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
}
