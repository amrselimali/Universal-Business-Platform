namespace Ubp.Core.Models;

/// <summary>
/// أعمدة بنود نتائج دورة المرتبات (0293): عمود لكل بند ظهر في تفاصيل
/// نتائج الدورة، مرتباً بالكود اليدوي للبند تصاعدياً، وغير المرقّم
/// (ومنها السطور النظامية بلا بند مرتبات كالأساسي والأوعية) بعد
/// المرقّمين، والترتيب الثانوي عند التساوي أو غياب الكود باسم البند
/// المعروض. عرض فقط — لا حساب يتغير.
/// </summary>
public static class PayrollResultColumns
{
    /// <summary>عمود بند واحد في جدول النتائج: كوده وسطر ممثل له وتصنيفه.</summary>
    public sealed class Column
    {
        public required string ItemCode { get; init; }
        /// <summary>سطر تفصيل ممثل للبند — مصدر الاسم والطبيعة والكود اليدوي.</summary>
        public required PayrollResultDetail Representative { get; init; }
        /// <summary>استحقاق/خصم/معلوماتي — PayrollResultDetailDisplay.</summary>
        public required string Kind { get; init; }
    }

    /// <summary>
    /// بناء الأعمدة من تفاصيل نتائج الدورة كلها: بند واحد = عمود واحد
    /// مهما تعدد الموظفون، والترتيب بالكود اليدوي ثم اسم البند المعروض
    /// (nameOf تحسم اسم السطور النظامية المترجم واسم البند باللغة الحالية).
    /// </summary>
    public static IReadOnlyList<Column> Build(
        IEnumerable<PayrollResultDetail> details,
        Func<PayrollResultDetail, string> nameOf)
    {
        var columns = details
            .GroupBy(d => d.ItemCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Column
            {
                ItemCode = g.Key,
                Representative = g.First(),
                Kind = PayrollResultDetailDisplay.KindOf(g.First())
            })
            .ToList();
        columns.Sort((a, b) =>
        {
            var byManual = CompareManual(a.Representative.ItemManualSortCode,
                b.Representative.ItemManualSortCode);
            if (byManual != 0) return byManual;
            var byName = string.Compare(nameOf(a.Representative),
                nameOf(b.Representative), StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName
                : string.Compare(a.ItemCode, b.ItemCode,
                    StringComparison.OrdinalIgnoreCase);
        });
        return columns;
    }

    /// <summary>
    /// الأعمدة الظاهرة في نتائج الدورة: نفس ترتيب Build مع إخفاء
    /// الأعمدة المعلوماتية (لا تؤثر في الصافي) من العرض فقط.
    /// </summary>
    public static IReadOnlyList<Column> BuildVisible(
        IEnumerable<PayrollResultDetail> details,
        Func<PayrollResultDetail, string> nameOf) =>
        Build(details, nameOf)
            .Where(c => c.Kind != PayrollResultDetailDisplay.Info)
            .ToList();

    /// <summary>قيمة الخلية بإشارتها المعروضة: الخصم سالب دائماً.</summary>
    public static decimal SignedAmount(Column column, decimal amount) =>
        column.Kind == PayrollResultDetailDisplay.Deduction
            ? -Math.Abs(amount)
            : amount;

    /// <summary>
    /// إجمالي عمود بند أسفل نتائج الدورة: مجموع قيمه بإشارتها
    /// المعروضة على نتائج الدورة المعروضة.
    /// </summary>
    public static decimal ColumnTotal(Column column,
        IEnumerable<decimal> amounts) =>
        amounts.Sum(amount => SignedAmount(column, amount));

    /// <summary>
    /// تقريب صرف فعلي للصافي لأقرب مضاعف لخطوة التقريب المضبوطة
    /// من الشاشة (0294) — الصافي المقرب هو مبلغ الصرف والقيود،
    /// ونصف الخطوة يُقرَّب بعيداً عن الصفر. خطوة صفر أو أقل = بلا تقريب.
    /// </summary>
    public static decimal RoundNet(decimal net, decimal step) =>
        step <= 0 ? decimal.Round(net, 2)
            : Math.Round(net / step, MidpointRounding.AwayFromZero) * step;

    /// <summary>المرقّم قبل غير المرقّم، وبين المرقّمين تصاعدياً.</summary>
    public static int CompareManual(int? left, int? right) => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => 1,
        (_, null) => -1,
        _ => left.Value.CompareTo(right.Value)
    };
}
