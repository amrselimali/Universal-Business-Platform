using Ubp.Core.Models;

namespace Ubp.Core.Models;

/// <summary>تسوية نهائية كاملة مع سطورها — للعرض والاعتماد والصرف.</summary>
public sealed class PayrollSettlementDetail
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeName { get; set; } = "";
    public DateOnly TerminationDate { get; set; }
    public DateOnly SettlementDate { get; set; }
    public string Status { get; set; } = "";
    public string SettlementType { get; set; } = "";
    public decimal TotalEntitlements { get; set; }
    public decimal TotalDeductions { get; set; }
    public decimal NetSettlement { get; set; }
    public decimal LeavePayment { get; set; }
    public decimal GratuityAmount { get; set; }
    /// <summary>صافي شهر الإنهاء المحاكى (0258 — المشكلة 4).</summary>
    public decimal NetSalary { get; set; }
    /// <summary>هل شمل قيد استحقاق التسوية صافي شهر الإنهاء (0258 — المشكلة 4).</summary>
    public bool IncludesMonthNet { get; set; }
    /// <summary>صف سلفة المطالبة المنشأ عند الاعتماد، إن وُجد (0258 — المشكلة 11).</summary>
    public Guid? ClaimAdvanceId { get; set; }
    /// <summary>حالة ملف المرتب قبل الإنهاء + نشاط الموظف قبل الإنهاء (0258 —
    /// تُستعادان عند إلغاء تسوية معتمدة، المشكلة 2).</summary>
    public string? PrevProfileStatus { get; set; }
    public bool? PrevEmployeeActive { get; set; }
    public Guid? CreatedBy { get; set; }
    public Guid? ApprovedBy { get; set; }
    public Guid? JournalEntryId { get; set; }
    public Guid? SettlementJournalId { get; set; }
    /// <summary>قيود تصفية التسوية كلها (0259 — الطفيفة 1: قيد لكل فرع)؛
    /// <c>SettlementJournalId</c> يحتفظ بالأول فقط للتوافق.</summary>
    public IReadOnlyList<Guid> ClearingEntryIds { get; set; } = Array.Empty<Guid>();
    public DateTime? PaidAt { get; set; }
    public Guid? PaymentJournalEntryId { get; set; }
    /// <summary>بيانات الإلغاء إن أُلغيت (المرحلة 4): من ألغى ومتى والسبب.</summary>
    public DateTime? CancelledAt { get; set; }
    public Guid? CancelledBy { get; set; }
    public string? CancelledByName { get; set; }
    public string? CancelNote { get; set; }
    public IReadOnlyList<PayrollSettlementLineInput> Lines { get; set; } =
        Array.Empty<PayrollSettlementLineInput>();
}
