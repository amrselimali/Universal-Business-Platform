namespace Ubp.Core.Models;

/// <summary>
/// تفاصيل فرق أي مطابقة (مخزون/عملاء/موردون/حساب) — تُفتح بالضغط على الفرق في
/// مركز الترحيل والمطابقات: المكوّنات المشروحة + المستندات/القيود المسبِّبة.
/// </summary>
public sealed class ReconciliationDetail
{
    /// <summary>stock | customers | suppliers | account.</summary>
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }

    /// <summary>جانب المستندات/الحركة.</summary>
    public decimal DocumentValue { get; set; }
    /// <summary>جانب الأستاذ (القيود المرحّلة).</summary>
    public decimal GlValue { get; set; }

    public decimal Difference =>
        Math.Round(DocumentValue - GlValue, 2, MidpointRounding.AwayFromZero);

    public decimal ExplainedTotal => Math.Round(Components.Sum(c => c.Amount), 2,
        MidpointRounding.AwayFromZero);

    /// <summary>الجزء غير المفسَّر (المفروض صفر).</summary>
    public decimal Unexplained => Math.Round(Difference - ExplainedTotal, 2,
        MidpointRounding.AwayFromZero);

    public string? Note { get; set; }
    public IReadOnlyList<ReconciliationComponent> Components { get; set; } =
        Array.Empty<ReconciliationComponent>();
    public IReadOnlyList<ReconciliationItem> Items { get; set; } =
        Array.Empty<ReconciliationItem>();
}

/// <summary>مكوّن من مكوّنات الفرق (مفتاح للترجمة + أثره على الفرق).</summary>
public sealed class ReconciliationComponent
{
    public string Key { get; set; } = "";
    public decimal Amount { get; set; }
}

/// <summary>مستند/قيد يفسّر جزءًا من الفرق (Amount = أثره على الفرق).</summary>
public sealed class ReconciliationItem
{
    public string Kind { get; set; } = "";
    public string? DocNo { get; set; }
    public DateTime? DocDate { get; set; }
    public string? Status { get; set; }
    public string? Description { get; set; }
    public decimal Amount { get; set; }
}
