namespace Ubp.Core;

/// <summary>
/// ترتيب طبيعي للأكواد اليدوية النصية: مقاطع الأرقام تُقارن بقيمتها
/// العددية لا حرفياً، فيأتي «2» قبل «10» و«E9» قبل «E16»، والحروف
/// بلا حساسية لحالة الأحرف، والفارغ أخيراً. يطابق دالة قاعدة البيانات
/// ubp_natural_sort_key (0320) حتى لا يختلف ترتيب الشاشة عن الكشف.
/// </summary>
public sealed class NaturalStringComparer : IComparer<string?>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (string.IsNullOrWhiteSpace(x)) return string.IsNullOrWhiteSpace(y) ? 0 : 1;
        if (string.IsNullOrWhiteSpace(y)) return -1;

        var a = x.Trim();
        var b = y.Trim();
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var startA = i;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                var startB = j;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var runA = a[startA..i].TrimStart('0');
                var runB = b[startB..j].TrimStart('0');
                // الأطول بعد حذف الأصفار البادئة هو الأكبر عددياً.
                var byLength = runA.Length.CompareTo(runB.Length);
                if (byLength != 0) return byLength;
                var byDigits = string.CompareOrdinal(runA, runB);
                if (byDigits != 0) return byDigits;
                continue;
            }

            var byChar = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
            if (byChar != 0) return byChar;
            i++;
            j++;
        }

        var byRemaining = (a.Length - i).CompareTo(b.Length - j);
        if (byRemaining != 0) return byRemaining;
        // تعادل طبيعي (مثل E16 وe16 أو 016 و16): ترتيب ثابت لا يعتمد على الإدخال.
        return string.CompareOrdinal(a, b);
    }
}
