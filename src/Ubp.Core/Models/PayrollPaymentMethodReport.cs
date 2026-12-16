using System.Text;

namespace Ubp.Core.Models;

/// <summary>سطر تقرير تجميع المرتبات حسب طريقة السداد: طريقة/خزينة/فرع (0309).</summary>
public sealed class PayrollPaymentMethodRow
{
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    public string MethodCode { get; set; } = "";
    public string MethodName { get; set; } = "";
    public string? TreasuryName { get; set; }
    public int PaymentsCount { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal TotalFees { get; set; }
}

/// <summary>
/// تقرير تجميع الدفعات المصروفة حسب طريقة السداد والخزينة والفرع لفترة مختارة —
/// بلا أي بيانات موظف شخصية (لا كود ولا اسم ولا رقم حساب).
/// </summary>
public sealed class PayrollPaymentMethodReport
{
    public Guid? BranchId { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<PayrollPaymentMethodRow> Rows { get; set; } = new();

    public int PaymentsCount => Rows.Sum(row => row.PaymentsCount);
    public decimal TotalAmount => Rows.Sum(row => row.TotalAmount);
    public decimal TotalFees => Rows.Sum(row => row.TotalFees);

    public static PayrollPaymentMethodReport Build(IEnumerable<PayrollPaymentMethodRow> rows,
        Guid? branchId, DateOnly from, DateOnly to) => new()
    {
        BranchId = branchId, From = from, To = to, Rows = rows.ToList()
    };

    public string ToCsv()
    {
        var builder = new StringBuilder();
        builder.AppendLine("Branch,MethodCode,MethodName,Treasury,PaymentsCount,TotalAmount,TotalFees");
        foreach (var row in Rows)
            builder.AppendLine(string.Join(',',
                Csv(row.BranchName), Csv(row.MethodCode), Csv(row.MethodName), Csv(row.TreasuryName),
                row.PaymentsCount.ToString(), row.TotalAmount.ToString("0.00"),
                row.TotalFees.ToString("0.00")));
        builder.AppendLine(string.Join(',', "", "", "", "TOTAL", PaymentsCount.ToString(),
            TotalAmount.ToString("0.00"), TotalFees.ToString("0.00")));
        return builder.ToString();
    }

    private static string Csv(string? value) =>
        value is null ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";
}
