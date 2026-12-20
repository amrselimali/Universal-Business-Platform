using System.Globalization;
using System.Text;

namespace Ubp.Core.Models;

/// <summary>نوع البند في تقرير القروض والجزاءات المستحقة.</summary>
public static class PayrollOutstandingKinds
{
    public const string All = "all";
    /// <summary>سلفة/قرض موظف (employee_advances).</summary>
    public const string Loan = "loan";
    /// <summary>جزاء موظف (employee_penalties).</summary>
    public const string Penalty = "penalty";

    public static string Normalize(string? value) =>
        value is Loan or Penalty ? value : All;
}

/// <summary>
/// حالات تقرير المستحقات: الحالة مشتقة لا مخزَّنة — من حالة مستند
/// السلفة (ملغي/قيد الاعتماد) ومن المتبقي وتواريخ الأقساط الحية،
/// بنفس مصدر خصم الدورات (التسويات على السلفة/سطر مصدر الجزاء).
/// </summary>
public static class PayrollOutstandingStatuses
{
    /// <summary>فلتر افتراضي: المستحقة فعلاً (مستحق + متأخر).</summary>
    public const string Due = "due";
    /// <summary>متبقٍّ موجب ولا قسط متأخر بعد.</summary>
    public const string Outstanding = "outstanding";
    /// <summary>متبقٍّ موجب وقسط (أو بند بلا خطة) تجاوز تاريخ استحقاقه.</summary>
    public const string Overdue = "overdue";
    /// <summary>مسدد بالكامل: المتبقي صفر أو أقل.</summary>
    public const string Settled = "settled";
    /// <summary>سلفة ملغاة أو مرفوضة — لا تُخصم أبداً.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>سلفة مسودة/معتمدة لم تُصرف بعد — لا تُخصم حتى الترحيل.</summary>
    public const string Pending = "pending";
    /// <summary>فلتر: كل الحالات بما فيها المسدد والملغي وقيد الاعتماد.</summary>
    public const string All = "all";

    public static string NormalizeFilter(string? value) => value switch
    {
        Outstanding or Overdue or Settled or Cancelled or All => value,
        _ => Due
    };

    public static bool Matches(string filter, string status) => filter switch
    {
        Due => status is Outstanding or Overdue,
        All => true,
        _ => status == filter
    };
}

/// <summary>فلاتر تقرير القروض والجزاءات المستحقة.</summary>
public sealed class PayrollOutstandingFilter
{
    public Guid? BranchId { get; set; }
    public Guid? EmployeeId { get; set; }
    /// <summary>all | loan | penalty.</summary>
    public string Kind { get; set; } = PayrollOutstandingKinds.All;
    /// <summary>due (افتراضي) | outstanding | overdue | settled | cancelled | all.</summary>
    public string Status { get; set; } = PayrollOutstandingStatuses.Due;
}

/// <summary>
/// سطر قرض/جزاء واحد في تقرير المستحقات. الإجمالي والمسدد من مصدر
/// خصم الدورات نفسه: المسدد مجموع تسويات السلفة، وللجزاء مجموع
/// التسويات على سطر مصدره — والمتبقي = الإجمالي − المسدد فعلياً.
/// حقول القسط التالي/المتأخر الخام من الأقساط الحية (غير المحالة)،
/// والحالة والمبالغ المعروضة مشتقة في <see cref="PayrollOutstandingReport.Build"/>.
/// </summary>
public sealed class PayrollOutstandingRow
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string EmployeeNameAr { get; set; } = "";
    public string? ManualSortCode { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    /// <summary>loan | penalty.</summary>
    public string Kind { get; set; } = PayrollOutstandingKinds.Loan;
    public string? DocNo { get; set; }
    public DateOnly DocDate { get; set; }
    /// <summary>حالة مستند السلفة الخام (posted/draft/approved/rejected/cancelled)؛ فارغة للجزاء.</summary>
    public string? RawStatus { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal PaidAmount { get; set; }
    /// <summary>هل توجد خطة تقسيط حية؟ بلا خطة يستحق المتبقي كاملاً بتاريخ المستند.</summary>
    public bool HasPlan { get; set; }
    /// <summary>متبقي أقدم قسط حي مفتوح/جزئي (amount − paid_amount) قبل سقف المتبقي الكلي.</summary>
    public decimal? NextInstallmentRemaining { get; set; }
    public DateOnly? NextInstallmentDueDate { get; set; }
    /// <summary>مجموع متبقي الأقساط الحية المفتوحة/الجزئية المتجاوزة تاريخ اليوم.</summary>
    public decimal OverdueInstallmentRemaining { get; set; }

    /// <summary>المتبقي المستحق = الإجمالي − المسدد فعلياً (قد يكون سالباً عند زيادة التسوية).</summary>
    public decimal RemainingAmount => TotalAmount - PaidAmount;
    /// <summary>الحالة المشتقة — تُضبط عند بناء التقرير.</summary>
    public string Status { get; set; } = PayrollOutstandingStatuses.Outstanding;
    /// <summary>القسط التالي/الأقدم المستحق بسقف المتبقي الكلي كما يخصمه المحرك.</summary>
    public decimal? NextInstallmentAmount { get; set; }
    public DateOnly? NextDueDate { get; set; }
    /// <summary>المتأخر فعلاً بسقف المتبقي الكلي.</summary>
    public decimal OverdueAmount { get; set; }
}

/// <summary>عناوين/تسميات CSV المترجمة — تمررها الشاشة بلغة العرض الحالية.</summary>
public sealed record PayrollOutstandingCsvLabels(
    string Code, string Employee, string Branch, string Kind, string DocNo,
    string DocDate, string Total, string Paid, string Remaining,
    string NextInstallment, string NextDueDate, string Overdue, string Status,
    string Totals, Func<string, string> KindLabel, Func<string, string> StatusLabel);

/// <summary>
/// تقرير القروض والجزاءات المستحقة: صفوف مفلترة بترتيب الكود اليدوي
/// وإجماليات، وتصدير CSV بنفس الأعمدة والصفوف المعروضة.
/// </summary>
public sealed class PayrollOutstandingReport
{
    public DateOnly AsOf { get; init; }
    public IReadOnlyList<PayrollOutstandingRow> Rows { get; init; } =
        Array.Empty<PayrollOutstandingRow>();
    public decimal TotalAmount => Rows.Sum(r => r.TotalAmount);
    public decimal PaidAmount => Rows.Sum(r => r.PaidAmount);
    public decimal RemainingAmount => Rows.Sum(r => r.RemainingAmount);
    public decimal OverdueAmount => Rows.Sum(r => r.OverdueAmount);

    /// <summary>
    /// يشتق حالة كل سطر وقسطه التالي ومتأخره، ثم يطبق فلاتر الفرع
    /// والموظف والنوع والحالة. الافتراضي (due) يعرض المستحق والمتأخر
    /// فقط؛ المسدد والملغي وقيد الاعتماد لا تظهر إلا باختيار صريح.
    /// </summary>
    public static PayrollOutstandingReport Build(
        IEnumerable<PayrollOutstandingRow> rows, PayrollOutstandingFilter filter,
        DateOnly asOf)
    {
        var kind = PayrollOutstandingKinds.Normalize(filter.Kind);
        var statusFilter = PayrollOutstandingStatuses.NormalizeFilter(filter.Status);
        var selected = rows
            .Where(r => filter.BranchId is null || r.BranchId == filter.BranchId)
            .Where(r => filter.EmployeeId is null || r.EmployeeId == filter.EmployeeId)
            .Where(r => kind == PayrollOutstandingKinds.All || r.Kind == kind)
            .Select(r => Derive(r, asOf))
            .Where(r => PayrollOutstandingStatuses.Matches(statusFilter, r.Status))
            .OrderBy(r => r.ManualSortCode is null)
            .ThenBy(r => r.ManualSortCode, NaturalStringComparer.Instance)
            .ThenBy(r => r.EmployeeCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.DocDate)
            .ThenBy(r => r.DocNo, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PayrollOutstandingReport { AsOf = asOf, Rows = selected };
    }

    private static PayrollOutstandingRow Derive(PayrollOutstandingRow row, DateOnly asOf)
    {
        row.NextInstallmentAmount = null;
        row.NextDueDate = null;
        row.OverdueAmount = 0m;

        if (row.Kind == PayrollOutstandingKinds.Loan)
        {
            if (row.RawStatus is "cancelled" or "rejected")
            { row.Status = PayrollOutstandingStatuses.Cancelled; return row; }
            if (row.RawStatus is not "posted")
            { row.Status = PayrollOutstandingStatuses.Pending; return row; }
        }
        if (row.RemainingAmount <= 0m)
        { row.Status = PayrollOutstandingStatuses.Settled; return row; }

        if (row.HasPlan)
        {
            // سقف المتبقي الكلي كما في محرك الخصم: القسط لا يتجاوز
            // متبقي البند كله ولو زاد متبقي القسط نفسه عنه.
            row.OverdueAmount = Math.Min(
                Math.Max(row.OverdueInstallmentRemaining, 0m), row.RemainingAmount);
            if (row.NextInstallmentRemaining is { } next && next > 0m)
            {
                row.NextInstallmentAmount = Math.Min(next, row.RemainingAmount);
                row.NextDueDate = row.NextInstallmentDueDate;
            }
            else
            {
                // خطة أقساطها مسددة وبقي متبقٍّ (تسويات غير موزعة على
                // الأقساط): المتبقي كله هو المستحق التالي بلا تاريخ قسط.
                row.NextInstallmentAmount = row.RemainingAmount;
            }
        }
        else
        {
            // بلا خطة: المتبقي كاملاً مستحق بتاريخ المستند، كما يخصمه المحرك.
            row.NextInstallmentAmount = row.RemainingAmount;
            row.NextDueDate = row.DocDate;
            row.OverdueAmount = row.DocDate < asOf ? row.RemainingAmount : 0m;
        }
        row.Status = row.OverdueAmount > 0m
            ? PayrollOutstandingStatuses.Overdue
            : PayrollOutstandingStatuses.Outstanding;
        return row;
    }

    /// <summary>
    /// CSV بنفس أعمدة وصفوف العرض وإجمالياته، بترميز UTF-8 مع BOM
    /// حتى تفتح العربية سليمة في Excel (نمط ReportExporter).
    /// </summary>
    public string ToCsv(PayrollOutstandingCsvLabels labels)
    {
        static string Esc(string value) =>
            "\"" + value.Replace("\"", "\"\"") + "\"";
        static string Num(decimal value) =>
            value.ToString("0.00", CultureInfo.InvariantCulture);
        static string Day(DateOnly? value) =>
            value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.AppendLine(string.Join(",", new[]
        {
            labels.Code, labels.Employee, labels.Branch, labels.Kind,
            labels.DocNo, labels.DocDate, labels.Total, labels.Paid,
            labels.Remaining, labels.NextInstallment, labels.NextDueDate,
            labels.Overdue, labels.Status
        }.Select(Esc)));
        foreach (var row in Rows)
            sb.AppendLine(string.Join(",", new[]
            {
                Esc(row.EmployeeCode), Esc(row.EmployeeNameAr),
                Esc(row.BranchName ?? ""), Esc(labels.KindLabel(row.Kind)),
                Esc(row.DocNo ?? ""), Day(row.DocDate),
                Num(row.TotalAmount), Num(row.PaidAmount),
                Num(row.RemainingAmount),
                row.NextInstallmentAmount is { } next ? Num(next) : "",
                Day(row.NextDueDate), Num(row.OverdueAmount),
                Esc(labels.StatusLabel(row.Status))
            }));
        sb.AppendLine(string.Join(",", new[]
        {
            Esc(""), Esc(labels.Totals), Esc(""), Esc(""), Esc(""), "",
            Num(TotalAmount), Num(PaidAmount), Num(RemainingAmount),
            "", "", Num(OverdueAmount), Esc("")
        }));
        return sb.ToString();
    }
}
