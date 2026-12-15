namespace Ubp.Core.Models;

/// <summary>فلاتر سجل التسويات (0303): الموظف، البند، الحالة، فترة تاريخ السريان.</summary>
public sealed class PayrollAdjustmentFilter
{
    public Guid? EmployeeId { get; set; }
    public Guid? PayrollItemId { get; set; }
    /// <summary>فارغ = كل الحالات.</summary>
    public string? Status { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public int Limit { get; set; } = 500;
}

/// <summary>إجراءات سجل تدقيق التسويات (0303).</summary>
public static class PayrollAdjustmentAuditActions
{
    public const string Created = "created";
    public const string Updated = "updated";
    public const string Approved = "approved";
    public const string Cancelled = "cancelled";
    public const string Calculated = "calculated";
    public const string Deleted = "deleted";
    /// <summary>رجعت مسودة بعد إلغاء الدورة التي حسبتها (0303).</summary>
    public const string ReturnedToDraft = "returned_to_draft";
}

/// <summary>سطر في سجل تدقيق التسويات: مين عمل إيه وامتى (0303).</summary>
public sealed class PayrollAdjustmentAuditRow
{
    public Guid Id { get; set; }
    public Guid AdjustmentId { get; set; }
    public string Action { get; set; } = "";
    public Guid? ActorUserId { get; set; }
    public string? ActorName { get; set; }
    public Guid? PayrollRunId { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>مبلغ التسوية كما سُجّل في سطر التدقيق (إن وُجد) — للعرض.</summary>
    public decimal? Amount { get; set; }
    /// <summary>سبب التسوية كما سُجّل في سطر التدقيق (إن وُجد) — للعرض.</summary>
    public string? Reason { get; set; }
}
