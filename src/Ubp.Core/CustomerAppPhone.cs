namespace Ubp.Core;

/// <summary>
/// رقم دخول تطبيق العملاء: أرقام فقط بالصيغة المحلية (01012345678)، فيتطابق ما يكتبه العميل
/// مع ما سجله الاستقبال سواء كُتب بمسافات أو بـ +20 / 0020.
/// </summary>
public static class CustomerAppPhone
{
    public static string? Normalize(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        // الأرقام العربية (٠١٢…) والفارسية (۰۱۲…) تُحوَّل لأرقام لاتينية — لوحة مفاتيح العميل قد تكتبها.
        var digits = new string(LatinDigits(phone).Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00")) digits = digits[2..];
        if (digits.StartsWith("20") && digits.Length == 12) digits = "0" + digits[2..];
        return digits.Length is >= 8 and <= 15 ? digits : null;
    }

    /// <summary>يحوّل الأرقام العربية/الفارسية إلى لاتينية ويترك باقي المحارف (لكلمات المرور أيضًا).</summary>
    public static string LatinDigits(string value) => new(value
        .Select(c => c is >= '\u0660' and <= '\u0669' ? (char)('0' + (c - '\u0660'))
            : c is >= '\u06F0' and <= '\u06F9' ? (char)('0' + (c - '\u06F0')) : c)
        .ToArray());
}
