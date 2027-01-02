namespace Ubp.Core.Models;

/// <summary>طريقة عرض سطور شاشة «تحصيلات مستحقة».</summary>
public enum DueCollectionViewMode
{
    /// <summary>سطر لكل جلسة تنفيذ لوحدها.</summary>
    PerSession,

    /// <summary>سطر مجمّع لكل خدمة محجوزة (سطر حجز) في الفترة.</summary>
    Aggregated
}

/// <summary>معيار ظهور الخدمة المنفذة في شاشة «تحصيلات مستحقة».</summary>
public enum DueCollectionCriterion
{
    /// <summary>
    /// قيمة المنفذ/المستهلك للحجز كله أكبر من المسدد + مبلغ التسوية — نفس
    /// معيار «غير مسدد» في تقرير الشفت على مستوى الحجز.
    /// </summary>
    ExecutedExceedsPaid,

    /// <summary>أي حجز عليه متبقي مستحق، حتى لو المنفذ أقل من المدفوع.</summary>
    AnyRemainingDue
}

/// <summary>فلاتر شاشة «تحصيلات مستحقة» — قراءة فقط.</summary>
public sealed class DueCollectionsFilter
{
    public Guid? BranchId { get; set; }
    public Guid? CustomerId { get; set; }

    /// <summary>تاريخ تنفيذ الجلسة من (شامل).</summary>
    public DateTime? From { get; set; }

    /// <summary>تاريخ تنفيذ الجلسة إلى (شامل).</summary>
    public DateTime? To { get; set; }

    public DueCollectionViewMode ViewMode { get; set; } = DueCollectionViewMode.PerSession;
    public DueCollectionCriterion Criterion { get; set; } =
        DueCollectionCriterion.ExecutedExceedsPaid;
}

/// <summary>
/// صف شاشة «تحصيلات مستحقة»: خدمة منفذة لعميل لم تُسدد كلياً أو جزئياً.
/// المسدد = العربون + مدفوعات الحجز (بما فيها التحميلات)، ومتبقي الحجز =
/// GREATEST(إجمالي الحجز − المسدد − مبلغ التسوية, 0)، وقيمة منفذ الحجز =
/// مجموع مستهلك كل سطوره بمعيار شاشة الخدمات المحجوزة × سعر الوحدة بسقف
/// إجمالي الحجز (دون خصم/ضريبة السطر).
/// </summary>
public sealed class DueCollectionRow
{
    /// <summary>معرّف جلسة التنفيذ — في وضع «لكل جلسة» فقط، وnull في المجمّع.</summary>
    public Guid? ExecutionId { get; set; }
    public Guid BookingLineId { get; set; }
    public Guid BookingId { get; set; }
    public string? BookingNo { get; set; }
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    /// <summary>الكود الورقي للعميلة من حقلها المخصص — يظهر جنب اسم الفرع في الصف الثاني.</summary>
    public string? CustomerPaperCode { get; set; }
    public string ItemName { get; set; } = "";

    /// <summary>تاريخ شراء الخدمة (تاريخ الحجز).</summary>
    public DateTime BookingDate { get; set; }

    /// <summary>تاريخ تنفيذ الجلسة — في المجمّع: آخر تنفيذ في الفترة.</summary>
    public DateTime ExecutionDate { get; set; }

    /// <summary>أول تنفيذ في الفترة — في وضع «لكل جلسة» يساوي تاريخ الجلسة.</summary>
    public DateTime FirstExecutionDate { get; set; }

    /// <summary>عدد جلسات التنفيذ (posted) لسطر الحجز داخل فترة الفلتر.</summary>
    public int PeriodSessionCount { get; set; }

    /// <summary>
    /// عدد الجلسات المنفذة للعميل منذ تاريخ شراء الخدمة شاملاً يوم الشراء:
    /// عدد تنفيذات (جلسات) نفس سطر الحجز/الخدمة بحالة posted فقط، من تاريخ
    /// الحجز (booking_date) شاملاً يوم الشراء حتى نهاية فترة الفلتر
    /// (أو اليوم إن لم يُحدَّد تاريخ «إلى»). لا يشمل جلسات العميل الأخرى.
    /// </summary>
    public int SessionsSincePurchase { get; set; }

    /// <summary>الكمية المنفذة في الجلسة — أو مجموع الفترة في المجمّع.</summary>
    public decimal ExecutedQty { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>قيمة المنفذ في الجلسة/الفترة = الكمية المنفذة × سعر الوحدة.</summary>
    public decimal ExecutedValue { get; set; }

    /// <summary>قيمة المنفذ/المستهلك للحجز كله بمعيار الخدمات المحجوزة.</summary>
    public decimal CumulativeExecutedValue { get; set; }

    /// <summary>إجمالي الحجز كله.</summary>
    public decimal BookingTotal { get; set; }

    /// <summary>المسدد على الحجز = العربون + مدفوعات الحجز.</summary>
    public decimal PaidAmount { get; set; }

    /// <summary>المستحق عن المنفذ على مستوى الحجز = GREATEST(قيمة منفذ الحجز − المسدد − التسوية, 0).</summary>
    public decimal DueForExecuted { get; set; }

    /// <summary>متبقي الحجز كله = GREATEST(إجمالي الحجز − المسدد − التسوية, 0).</summary>
    public decimal RemainingDue { get; set; }
}

/// <summary>نتيجة شاشة «تحصيلات مستحقة» مع كشف قص النتائج عند 500 سطر.</summary>
public sealed class DueCollectionsResult
{
    public IReadOnlyList<DueCollectionRow> Rows { get; set; } =
        Array.Empty<DueCollectionRow>();

    /// <summary>توجد سطور بعد الـ500 المعروضة (قُرئ 501 للكشف).</summary>
    public bool IsTruncated { get; set; }
}
