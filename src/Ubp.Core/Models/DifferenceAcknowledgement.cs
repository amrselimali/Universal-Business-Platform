namespace Ubp.Core.Models;

/// <summary>
/// اعتماد فرق في مركز الترحيل والمطابقات: يُسجَّل المبلغ المعتمد + سبب/ملاحظة + المستخدم
/// والتاريخ، ويُعرض الفرق بعدها كـ«معتمد» ما دام لم يتغيّر — 0228.
/// </summary>
public sealed class DifferenceAcknowledgement
{
    public Guid Id { get; set; }
    /// <summary>account | check | treasury.</summary>
    public string ScopeKind { get; set; } = "";
    /// <summary>معرّف الحساب/الخزينة كنص، أو مفتاح المطابقة (stock/customers/suppliers).</summary>
    public string ScopeKey { get; set; } = "";
    public Guid BranchId { get; set; }
    public DateTime PeriodFrom { get; set; }
    public DateTime PeriodTo { get; set; }
    public decimal Difference { get; set; }
    public string? Note { get; set; }
    public Guid? AcknowledgedBy { get; set; }
    public string? AcknowledgedByName { get; set; }
    public DateTimeOffset AcknowledgedAt { get; set; }
}

/// <summary>مدخلات اعتماد فرق.</summary>
public sealed class DifferenceAckInput
{
    public string ScopeKind { get; set; } = "";
    public string ScopeKey { get; set; } = "";
    public Guid? BranchId { get; set; }
    public DateTime? PeriodFrom { get; set; }
    public DateTime? PeriodTo { get; set; }
    public decimal Difference { get; set; }
    public string? Note { get; set; }
}
