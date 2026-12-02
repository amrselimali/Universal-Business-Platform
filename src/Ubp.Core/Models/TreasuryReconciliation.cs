namespace Ubp.Core.Models;

/// <summary>
/// سطر مطابقة رصيد خزينة كما يظهر في الشفت (النقد المعدود أو المتوقع) مع رصيد حسابها
/// في الأستاذ (القيود المرحّلة فقط) — قسم «مطابقة أرصدة الخزائن» بمركز الترحيل والمطابقات.
/// </summary>
public sealed class ShiftGlReconciliationRow
{
    public Guid TreasuryId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string TreasuryType { get; set; } = TreasuryTypes.Cash;

    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";

    /// <summary>فرع الشفت المستخدم في حساب الأستاذ (للخزائن المشتركة).</summary>
    public Guid BranchId { get; set; }
    public Guid? ShiftId { get; set; }
    public string? ShiftCode { get; set; }
    public string? ShiftStatus { get; set; }
    public DateTimeOffset? OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public decimal OpeningCash { get; set; }
    public decimal ExpectedCash { get; set; }
    public decimal? CountedCash { get; set; }
    public decimal Variance { get; set; }

    /// <summary>رصيد الخزينة في الشفت = النقد المعدود إن وُجد، وإلا المتوقع.</summary>
    public decimal ShiftBalance { get; set; }

    /// <summary>رصيد حساب الخزينة في الأستاذ (قيود مرحّلة فقط حتى الآن).</summary>
    public decimal GlBalance { get; set; }

    public decimal Difference =>
        Math.Round(ShiftBalance - GlBalance, 2, MidpointRounding.AwayFromZero);

    public bool HasVariance => Difference != 0;
    public bool HasShift => ShiftId is not null;
}

/// <summary>تحليل الفرق بين رصيد الخزينة في الشفت ورصيدها في الأستاذ مع مصادره.</summary>
public sealed class ShiftGlReconciliationDetail
{
    public ShiftGlReconciliationRow Row { get; set; } = new();

    /// <summary>رصيد الأستاذ لحساب الخزينة **قبل** فتح الشفت.</summary>
    public decimal GlBeforeOpen { get; set; }

    /// <summary>فرق أول المدة = رصيد افتتاح الشفت − رصيد الأستاذ قبل فتحه.</summary>
    public decimal OpeningGap { get; set; }

    /// <summary>حركة الشفت (نفس «حركة اليوم» في تقرير الشفت).</summary>
    public decimal Movement { get; set; }

    /// <summary>الجزء المُرحّل من حركة الشفت (قيود رُحّلت أثناء نافذة الشفت).</summary>
    public decimal PostedInShift { get; set; }

    /// <summary>حركة الشفت غير المُرحّلة = الحركة − المُرحّل داخل الشفت.</summary>
    public decimal UnpostedMovement { get; set; }

    /// <summary>أثر القيود المُرحّلة على حساب الخزينة **بعد** الشفت (سالب داخل الفرق).</summary>
    public decimal PostedAfterShift { get; set; }

    /// <summary>فرق عدّ النقدية في الشفت (معدود − متوقع).</summary>
    public decimal CountVariance { get; set; }

    /// <summary>مجموع المكوّنات المشروحة.</summary>
    public decimal ExplainedTotal =>
        Math.Round(OpeningGap + UnpostedMovement + CountVariance + PostedAfterShift, 2,
            MidpointRounding.AwayFromZero);

    /// <summary>الجزء غير المفسَّر من الفرق (يجب أن يكون صفرًا).</summary>
    public decimal Unexplained =>
        Math.Round(Row.Difference - ExplainedTotal, 2, MidpointRounding.AwayFromZero);

    public IReadOnlyList<ShiftGlReconciliationItem> Items { get; set; } =
        Array.Empty<ShiftGlReconciliationItem>();
}

/// <summary>مستند/حركة تفسّر جزءًا من الفرق مع أثره على الفرق (موجب = يزيد الفرق).</summary>
public sealed class ShiftGlReconciliationItem
{
    /// <summary>نوع المصدر: opening_gap / draft_entry / voucher_no_entry / draft_expense /
    /// posted_after / count_variance.</summary>
    public string Kind { get; set; } = "";
    public string? DocNo { get; set; }
    public DateTime? DocDate { get; set; }
    public string? Status { get; set; }
    public string? Description { get; set; }
    public decimal Amount { get; set; }
}
