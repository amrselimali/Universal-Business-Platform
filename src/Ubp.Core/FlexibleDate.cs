using System.Globalization;

namespace Ubp.Core;

/// <summary>
/// تحليل تاريخ مكتوب يدوياً بالصيغ الشائعة (يوم/شهر/سنة أو سنة-شهر-يوم)
/// بصرف النظر عن ثقافة خادم التشغيل وتقويمها: الصيغ ميلادية دائماً
/// والأرقام العربية المشرقية (٠١٢٣) مقبولة. الفارغ يعني «بلا تاريخ».
/// </summary>
public static class FlexibleDate
{
    private static readonly string[] Formats =
    {
        "yyyy-MM-dd", "yyyy/MM/dd",
        "dd/MM/yyyy", "d/M/yyyy",
        "dd-MM-yyyy", "d-M-yyyy",
        "dd.MM.yyyy", "d.M.yyyy"
    };

    /// <summary>يحلّل النص؛ الفارغ ينجح بقيمة null، والصيغة الخاطئة تفشل صراحة.</summary>
    public static bool TryParse(string? text, out DateTime? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var normalized = NormalizeDigits(text.Trim());
        if (DateTime.TryParseExact(normalized, Formats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            value = parsed.Date;
            return true;
        }
        return false;
    }

    /// <summary>العرض الموحّد داخل الحقول: سنة-شهر-يوم بأرقام غربية.</summary>
    public static string? Format(DateTime? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string NormalizeDigits(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            // أرقام عربية مشرقية ٠-٩ ومشرقية فارسية ۰-۹ إلى غربية.
            if (chars[i] is >= '٠' and <= '٩') chars[i] = (char)('0' + (chars[i] - '٠'));
            else if (chars[i] is >= '۰' and <= '۹') chars[i] = (char)('0' + (chars[i] - '۰'));
        }
        return new string(chars);
    }
}
