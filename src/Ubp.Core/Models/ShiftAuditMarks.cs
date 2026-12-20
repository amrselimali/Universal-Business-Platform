namespace Ubp.Core.Models;

/// <summary>أقسام تقرير الشفت التي تحمل علامة Audit — 0317.</summary>
public static class ShiftAuditSections
{
    /// <summary>الجدول الرئيسي: صفوف العملاء/الخدمات.</summary>
    public const string Collections = "collections";
    /// <summary>جزء المصروفات التشغيلية.</summary>
    public const string Expenses = "expenses";
    /// <summary>جزء أرصدة/عدّ الخزائن.</summary>
    public const string CashCounts = "cash_counts";
    /// <summary>جزء رصيد عدادات الأجهزة.</summary>
    public const string Meters = "meters";
}

/// <summary>
/// علامة Audit على صف واحد في تقرير شفت مغلق تحت المراجعة. الهوية ثابتة داخل
/// الشفت (القسم + مفتاح مصدر الصف) لا بترتيب العرض، وإلغاء العلامة يبقي السجل
/// بمن ألغى ومتى. لا أثر للعلامة على أي حساب أو اعتماد.
/// </summary>
public sealed class ShiftAuditMark
{
    public Guid Id { get; set; }
    public Guid ShiftId { get; set; }
    public string Section { get; set; } = "";
    public string RowKey { get; set; } = "";
    public bool IsMarked { get; set; }
    public Guid? MarkedBy { get; set; }
    public string? MarkedByName { get; set; }
    public DateTimeOffset MarkedAt { get; set; }
}
