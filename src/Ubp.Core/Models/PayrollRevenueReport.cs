using System.Text;

namespace Ubp.Core.Models;

/// <summary>
/// خلية إيراد واحدة لتقرير «الإيرادات» في تقارير المرتبات: موظف ×
/// تصنيف صنف، بمجموع إيراد الشفتات المنسوب له في الفترة من كل
/// المصادر. الموظف فارغ يعني إيراداً بلا موظف مسؤول، ويظهر في صف
/// «سيلفى». التصنيف فارغ يعني صنفاً بلا تصنيف، في عمود «بدون تصنيف».
/// </summary>
public sealed class PayrollRevenueCell
{
    public Guid? EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeNameAr { get; set; }
    public string? ManualSortCode { get; set; }
    public Guid? CategoryId { get; set; }
    public string? CategoryCode { get; set; }
    public string? CategoryNameAr { get; set; }
    public string? CategoryNameEn { get; set; }
    public decimal Revenue { get; set; }
}

/// <summary>أنواع مصادر سطر تفصيل خلية تقرير الإيرادات.</summary>
public static class PayrollRevenueSources
{
    public const string Execution = "execution";
    public const string EmployeeSession = "employee_session";
    public const string SalesInvoice = "sales_invoice";
    public const string SettlementDifference = "settlement_difference";
    public const string TransferOut = "transfer_out";
    public const string TransferIn = "transfer_in";
}

/// <summary>
/// سطر مصدر واحد مكوّن لخلية موظف × تصنيف في تقرير الإيرادات،
/// بقيمته بإشارتها؛ مجموع سطور الخلية يطابق قيمتها في الجدول.
/// </summary>
public sealed class PayrollRevenueDetailLine
{
    public string SourceType { get; set; } = "";
    public DateOnly DocDate { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemNameAr { get; set; }
    public string? Reference { get; set; }
    public decimal Revenue { get; set; }
}

/// <summary>عمود تصنيف في تقرير الإيرادات — من تصنيفات البيانات الفعلية.</summary>
public sealed record PayrollRevenueColumn(
    Guid? CategoryId, string Code, string NameAr, string NameEn);

/// <summary>
/// صف موظف في تقرير الإيرادات: قيمه لكل عمود وإجمالي الصف.
/// الموظف فارغ هو صف «سيلفى»: إيراد الشفتات بلا موظف مسؤول.
/// </summary>
public sealed class PayrollRevenueRow
{
    public Guid? EmployeeId { get; init; }
    public bool IsSelfie => EmployeeId is null;
    public string Code { get; init; } = "";
    public string NameAr { get; init; } = "";
    public string? ManualSortCode { get; init; }
    public IReadOnlyDictionary<Guid, decimal> Values { get; init; } =
        new Dictionary<Guid, decimal>();
    public decimal Uncategorized { get; init; }
    public decimal Total { get; init; }

    public decimal ValueOf(PayrollRevenueColumn column) =>
        column.CategoryId is { } id
            ? Values.GetValueOrDefault(id)
            : Uncategorized;
}

/// <summary>
/// تقرير الإيرادات كاملاً: أعمدة التصنيفات، صفوف الموظفين بترتيب الكود
/// اليدوي، إجماليات الأعمدة، وسطر الإيراد النقدي (إجمالي تحصيلات الفترة
/// بمنطق نسبة الإدارة) أسفل الإجمالي.
/// </summary>
public sealed class PayrollRevenueReport
{
    public Guid? BranchId { get; init; }
    public string? BranchName { get; init; }
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public string RevenueBasis { get; init; } = PayrollCommissionRevenueBases.Net;
    public IReadOnlyList<PayrollRevenueColumn> Columns { get; init; } =
        Array.Empty<PayrollRevenueColumn>();
    public IReadOnlyList<PayrollRevenueRow> Rows { get; init; } =
        Array.Empty<PayrollRevenueRow>();
    public decimal CashRevenue { get; init; }

    public decimal ColumnTotal(PayrollRevenueColumn column) =>
        Rows.Sum(r => r.ValueOf(column));

    public decimal GrandTotal => Rows.Sum(r => r.Total);

    /// <summary>بناء المحور من خلايا المستودع — ترتيب الموظفين بالكود اليدوي.</summary>
    public static PayrollRevenueReport Build(Guid? branchId, string? branchName,
        DateOnly from, DateOnly to, string revenueBasis,
        IReadOnlyList<PayrollRevenueCell> cells, decimal cashRevenue)
    {
        var columns = cells
            .GroupBy(c => c.CategoryId)
            .Select(g => new PayrollRevenueColumn(g.Key,
                g.First().CategoryCode ?? "",
                g.First().CategoryNameAr ?? "بدون تصنيف",
                g.First().CategoryNameEn ?? "Uncategorized"))
            .OrderBy(c => c.CategoryId is null)
            .ThenBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.NameAr, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var rows = cells
            .GroupBy(c => c.EmployeeId)
            .Select(g => new PayrollRevenueRow
            {
                EmployeeId = g.Key,
                Code = g.First().EmployeeCode ?? "",
                NameAr = g.First().EmployeeNameAr ?? "سيلفى",
                ManualSortCode = g.First().ManualSortCode,
                Values = g.Where(c => c.CategoryId is not null)
                    .GroupBy(c => c.CategoryId!.Value)
                    .ToDictionary(x => x.Key, x => x.Sum(c => c.Revenue)),
                Uncategorized = g.Where(c => c.CategoryId is null)
                    .Sum(c => c.Revenue),
                Total = g.Sum(c => c.Revenue)
            })
            .OrderBy(r => r.IsSelfie)
            .ThenBy(r => r.ManualSortCode is null)
            .ThenBy(r => r.ManualSortCode, NaturalStringComparer.Instance)
            .ThenBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PayrollRevenueReport
        {
            BranchId = branchId, BranchName = branchName,
            From = from, To = to, RevenueBasis = revenueBasis,
            Columns = columns, Rows = rows, CashRevenue = cashRevenue
        };
    }

    /// <summary>تصدير CSV بنفس تنسيق التقرير: صفوف، إجمالي، إيراد نقدي.</summary>
    public string ToCsv()
    {
        static string Esc(string value) =>
            "\"" + value.Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",",
            new[] { Esc("الموظف") }
                .Concat(Columns.Select(c => Esc(c.NameAr)))
                .Concat(new[] { Esc("الإجمالي") })));
        foreach (var row in Rows)
            sb.AppendLine(string.Join(",",
                new[] { Esc(row.IsSelfie ? "سيلفى" : $"{row.Code} — {row.NameAr}") }
                    .Concat(Columns.Select(c => row.ValueOf(c).ToString("0.00")))
                    .Concat(new[] { row.Total.ToString("0.00") })));
        sb.AppendLine(string.Join(",",
            new[] { Esc("الإجمالي") }
                .Concat(Columns.Select(c => ColumnTotal(c).ToString("0.00")))
                .Concat(new[] { GrandTotal.ToString("0.00") })));
        sb.AppendLine(string.Join(",",
            new[] { Esc("الإيراد النقدي") }
                .Concat(Columns.Select(_ => ""))
                .Concat(new[] { CashRevenue.ToString("0.00") })));
        return sb.ToString();
    }
}
