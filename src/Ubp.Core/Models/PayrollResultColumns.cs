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

    /// <summary>
    /// عمود معروض في سجل المرتبات: بند واحد، أو بنود مختارة من الشاشة
    /// مجمعة في عمود واحد بمجموع قيمها بإشاراتها (تقرير المرتبات).
    /// </summary>
    public sealed class DisplayColumn
    {
        public required IReadOnlyList<Column> Items { get; init; }
        public bool IsGroup { get; init; }
        /// <summary>اسم عمود التجميع كما كتبه المستخدم؛ فارغ = الاسم الافتراضي.</summary>
        public string? Label { get; init; }
        public Column Representative => Items[0];
    }

    /// <summary>
    /// تجميع البنود المختارة في عمود واحد عند موضع أول بند مختار،
    /// وبقية الأعمدة كما هي وبنفس ترتيبها. بلا اختيار: كل بند عموده.
    /// </summary>
    public static IReadOnlyList<DisplayColumn> BuildDisplay(
        IReadOnlyList<Column> columns,
        IReadOnlyCollection<string>? groupedItemCodes,
        string? groupLabel = null) =>
        BuildDisplay(columns, groupedItemCodes is { Count: > 0 }
            ? new[]
            {
                new PayrollReportGrouping
                {
                    Name = groupLabel ?? "",
                    ItemCodes = groupedItemCodes.ToList()
                }
            }
            : Array.Empty<PayrollReportGrouping>());

    /// <summary>
    /// أكثر من عمود تجميع (0310): كل عمود تجميع يظهر عند موضع أول
    /// بند من بنوده بمجموع بنوده بإشاراتها، وبقية البنود أعمدتها
    /// كما هي وبنفس ترتيبها. بند مكرر في عمودين (لا تسمح الشاشة
    /// ولا الحفظ به) يبقى في أول عمود فقط حتى لا يتضاعف في العرض.
    /// بلا أي تجميع: كل بند عموده كما هو.
    /// </summary>
    public static IReadOnlyList<DisplayColumn> BuildDisplay(
        IReadOnlyList<Column> columns,
        IReadOnlyList<PayrollReportGrouping>? groups)
    {
        var byCode = columns.ToDictionary(c => c.ItemCode,
            StringComparer.OrdinalIgnoreCase);
        var position = columns.Select((c, i) => (c.ItemCode, i))
            .ToDictionary(x => x.ItemCode, x => x.i,
                StringComparer.OrdinalIgnoreCase);
        var owner = new Dictionary<string, DisplayColumn>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups ?? Array.Empty<PayrollReportGrouping>())
        {
            var items = (group.ItemCodes ?? new List<string>())
                .Where(code => byCode.ContainsKey(code) &&
                    !owner.ContainsKey(code))
                .Select(code => byCode[code])
                .Distinct()
                .ToList();
            if (items.Count == 0) continue;
            // بنود العمود بترتيب ظهورها في السجل لا بترتيب اختيارها.
            items.Sort((a, b) => position[a.ItemCode]
                .CompareTo(position[b.ItemCode]));
            var display = new DisplayColumn
            {
                Items = items, IsGroup = true,
                Label = string.IsNullOrWhiteSpace(group.Name)
                    ? null : group.Name.Trim()
            };
            foreach (var item in items) owner[item.ItemCode] = display;
        }
        var result = new List<DisplayColumn>();
        var placed = new HashSet<DisplayColumn>();
        foreach (var column in columns)
        {
            if (owner.TryGetValue(column.ItemCode, out var display))
            {
                if (placed.Add(display)) result.Add(display);
                continue;
            }
            result.Add(new DisplayColumn { Items = new[] { column } });
        }
        return result;
    }

    /// <summary>
    /// مجموع عمود معروض لموظف بإشارات بنوده؛ null إن لم يظهر أي بند
    /// منه عند الموظف (تُعرض شرطة لا صفراً مخترعاً).
    /// </summary>
    public static decimal? DisplaySignedTotal(DisplayColumn display,
        Func<Column, decimal?> amountOf)
    {
        decimal? total = null;
        foreach (var item in display.Items)
            if (amountOf(item) is { } amount)
                total = (total ?? 0m) + SignedAmount(item, amount);
        return total;
    }

    /// <summary>
    /// نص خانة اختيار بنود التجميع بعد الاختيار: أسماء البنود بلغة
    /// العرض (nameOf) لا أكوادها، بترتيب ظهورها في السجل/القسيمة
    /// (orderedCodes) لا بترتيب الضغط عليها.
    /// </summary>
    public static string SelectionText(
        IEnumerable<string> orderedCodes,
        IReadOnlyCollection<string> selectedCodes,
        Func<string, string> nameOf,
        string separator) =>
        string.Join(separator, orderedCodes
            .Where(code => selectedCodes.Contains(
                code, StringComparer.OrdinalIgnoreCase))
            .Select(nameOf));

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
