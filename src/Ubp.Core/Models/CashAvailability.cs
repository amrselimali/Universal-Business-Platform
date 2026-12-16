namespace Ubp.Core.Models;

/// <summary>
/// سطر واحد في تفصيل فحص النقدية المتاحة: مكوّن من مكوّنات معادلة
/// حارس الخزينة نفسها، ومجموع السطور هو الرقم الذي يفحص عليه الحارس.
/// </summary>
public sealed class CashAvailabilityLine
{
    /// <summary>مفتاح ترجمة يشرح المكوّن بلغة عرض البرنامج.</summary>
    public string LabelKey { get; set; } = "";
    /// <summary>المبلغ بإشارته: الحاجز للصرف سالب، والوارد موجب.</summary>
    public decimal Amount { get; set; }
    /// <summary>true إن كان السطر جزءاً من أول المدة لا من حركة الفترة.</summary>
    public bool IsOpening { get; set; }
}

/// <summary>
/// فحص نقدية خزينة واحدة داخل فرع واحد: أول المدة والحركات مفصلة
/// والرصيد المتاح للصرف، بنفس معادلة حارس الخزينة وعزل الفرع —
/// الخزينة المشتركة تظهر تحت كل فرع برقم ذلك الفرع وحده.
/// </summary>
public sealed class TreasuryCashAvailability
{
    public Guid TreasuryId { get; set; }
    public string TreasuryCode { get; set; } = "";
    public string TreasuryName { get; set; } = "";
    public bool IsCompanyWide { get; set; }
    /// <summary>هل للفرع شفت مفتوح الآن (به تتحدد معادلة الحارس).</summary>
    public bool HasOpenShift { get; set; }
    public DateTimeOffset? ShiftOpenedAt { get; set; }
    public IReadOnlyList<CashAvailabilityLine> Lines { get; set; } =
        Array.Empty<CashAvailabilityLine>();
    /// <summary>أول المدة: مجموع سطور الافتتاح.</summary>
    public decimal Opening => Lines.Where(l => l.IsOpening).Sum(l => l.Amount);
    /// <summary>الرصيد المتاح للصرف: رقم حارس الخزينة نفسه.</summary>
    public decimal Available { get; set; }
}

/// <summary>فحص النقدية المتاحة لفرع واحد بكل خزائنه، منفصلاً عن باقي الفروع.</summary>
public sealed class BranchCashAvailability
{
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public IReadOnlyList<TreasuryCashAvailability> Treasuries { get; set; } =
        Array.Empty<TreasuryCashAvailability>();
}
