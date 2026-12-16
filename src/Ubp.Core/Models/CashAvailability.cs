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
    /// <summary>آخر عد نقدي مسجل في شفت مقفول لنفس الخزينة والفرع؛
    /// null إن لا عدّ سابق فيُعرض شرطة لا صفر مخترع.</summary>
    public decimal? LastCountedCash { get; set; }
    /// <summary>وقت إغلاق الشفت صاحب آخر عد نقدي.</summary>
    public DateTimeOffset? LastCountedAt { get; set; }
    /// <summary>كود الشفت صاحب آخر عد نقدي كما هو مسجل.</summary>
    public string LastCountedShiftCode { get; set; } = "";
    /// <summary>الفرق بإشارته: آخر المدة ناقص آخر عد نقدي؛
    /// null بلا عدّ سابق فلا فرق يُعرض.</summary>
    public decimal? CountedDifference => LastCountedCash is { } counted
        ? Math.Round(Available - counted, 2, MidpointRounding.AwayFromZero)
        : null;
}

/// <summary>فحص النقدية المتاحة لفرع واحد بكل خزائنه، منفصلاً عن باقي الفروع.</summary>
public sealed class BranchCashAvailability
{
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public IReadOnlyList<TreasuryCashAvailability> Treasuries { get; set; } =
        Array.Empty<TreasuryCashAvailability>();
}

/// <summary>مفاتيح أرقام فحص النقدية القابلة للضغط: أول المدة وآخر
/// المدة وآخر عد نقدي وفرقه عن آخر المدة، وباقي الأرقام مفاتيحها
/// هي مفاتيح ترجمة سطور التفصيل نفسها.</summary>
public static class CashAvailabilityKeys
{
    public const string OpeningTotal = "treasury.cash_check.opening_total";
    public const string Closing = "treasury.cash_check.closing_available";
    public const string LastCounted = "treasury.cash_check.last_counted";
    public const string CountedDifference =
        "treasury.cash_check.counted_difference";
    /// <summary>سطر ما قبل آخر عد في تفصيل الفرق بلا شفت مفتوح،
    /// يُضغط لمستنداته التي تقفل عليه.</summary>
    public const string CountedDifferenceResidual =
        "treasury.cash_check.counted_difference_residual";
}

/// <summary>
/// سطر واحد في تفصيل رقم مضغوط من فحص النقدية المتاحة: مستند فعلي
/// (قيد/سند/مصروف...) بتاريخه ورقمه وبيانه ومبلغه بإشارته، أو مكوّن
/// من مكوّنات الرقم يُضغط بدوره لعرض مستنداته. مجموع السطور يقفل
/// على الرقم المضغوط، وأي فرق يظهر سطراً صريحاً لا يُخفى.
/// </summary>
public sealed class CashAvailabilityDetailLine
{
    /// <summary>تاريخ المستند (ويوم الأسبوع يُعرض تحته في الواجهة).</summary>
    public DateTime? Date { get; set; }
    /// <summary>مفتاح ترجمة نوع المستند أو المكوّن بلغة عرض البرنامج.</summary>
    public string DocumentKey { get; set; } = "";
    /// <summary>رقم المستند كما هو مسجل، فارغ إن بلا رقم.</summary>
    public string DocumentNo { get; set; } = "";
    /// <summary>البيان المسجل على المستند (طرف/ملاحظات/وصف).</summary>
    public string Description { get; set; } = "";
    /// <summary>مفتاح ترجمة بيان مولّد (عدّ الشفت مثلاً) يقدَّم على البيان الخام.</summary>
    public string DescriptionKey { get; set; } = "";
    /// <summary>وسائط بيان الترجمة المولّد.</summary>
    public string[] DescriptionArgs { get; set; } = Array.Empty<string>();
    /// <summary>مفتاح ترجمة توضيح إضافي (مصدر القيد مثلاً)، فارغ إن لا شيء.</summary>
    public string NoteKey { get; set; } = "";
    /// <summary>مفتاح ترجمة حالة المستند (مسودة/مرحّل)، فارغ إن لا حالة.</summary>
    public string StatusKey { get; set; } = "";
    /// <summary>المبلغ بإشارته كما دخل في حساب حارس الخزينة.</summary>
    public decimal Amount { get; set; }
    /// <summary>مفتاح المكوّن إن كان السطر مكوّناً قابلاً للضغط لمستنداته.</summary>
    public string? DrillKey { get; set; }
}

/// <summary>
/// تفصيل رقم واحد مضغوط من فحص النقدية المتاحة لخزينة داخل فرع:
/// سطوره ومستنداته، والرقم المتوقع من حساب حارس الخزينة نفسه لحظة
/// الضغط، والفرق بين مجموع السطور وذلك الرقم إن وُجد.
/// </summary>
public sealed class CashAvailabilityDetail
{
    /// <summary>مفتاح ترجمة عنوان الرقم المضغوط.</summary>
    public string TitleKey { get; set; } = "";
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public Guid TreasuryId { get; set; }
    public string TreasuryCode { get; set; } = "";
    public string TreasuryName { get; set; } = "";
    /// <summary>الرقم من حساب حارس الخزينة نفسه، لا من مجموع السطور.</summary>
    public decimal ExpectedAmount { get; set; }
    public IReadOnlyList<CashAvailabilityDetailLine> Lines { get; set; } =
        Array.Empty<CashAvailabilityDetailLine>();
    /// <summary>مجموع سطور التفصيل.</summary>
    public decimal LinesTotal => Lines.Sum(l => l.Amount);
    /// <summary>الفرق عن الرقم المضغوط؛ صفر يعني أن السطور تقفل عليه.</summary>
    public decimal Difference => ExpectedAmount - LinesTotal;
}
