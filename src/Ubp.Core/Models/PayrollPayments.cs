namespace Ubp.Core.Models;

public sealed class PayrollPayment
{
    public Guid Id { get; set; }
    public Guid PayrollRunId { get; set; }
    public Guid EmployeeId { get; set; }
    public string PaymentMethodCode { get; set; } = "";
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string? ExternalReference { get; set; }
    public string IdempotencyKey { get; set; } = "";
    /// <summary>الخزينة التي صُرف منها (0245) — null للدفعات القديمة قبل ربط الخزائن.</summary>
    public Guid? TreasuryId { get; set; }
    /// <summary>قيد الصرف المحاسبي (0245) — null إن لم يُنشأ بعد.</summary>
    public Guid? JournalEntryId { get; set; }
    /// <summary>تاريخ الصرف المختار (0245) — يُملأ من created_at للدفعات القديمة.</summary>
    public DateTime? PaidAt { get; set; }
    /// <summary>التسوية النهائية المصروفة (0246) — null لدفعات الدورات.</summary>
    public Guid? SettlementId { get; set; }
    /// <summary>عمولة التحويل المنفذة مع الدفعة من خطة السداد (0288).</summary>
    public decimal TransferFee { get; set; }
    /// <summary>سطر خطة السداد المنفذ (0288) — null للدفع بلا خطة.</summary>
    public Guid? PaymentPlanLineId { get; set; }
    /// <summary>اسم الخزينة للعرض فقط (ضم treasuries — ليس عموداً).</summary>
    public string? TreasuryName { get; set; }
    /// <summary>اسم وسيلة الصرف للعرض فقط (ضم treasury_methods — ليس عموداً).</summary>
    public string? MethodNameAr { get; set; }
    public string? MethodNameEn { get; set; }
}

public sealed class PayrollJournalLink
{
    public Guid Id { get; set; }
    public Guid PayrollRunId { get; set; }
    public Guid? JournalEntryId { get; set; }
    public string PostingType { get; set; } = "accrual";
    public string Status { get; set; } = "pending";
}

/// <summary>صف (موظف ← مبلغ) يُستخدم في حراس الصرف: صافي مستحق أو مجموع مدفوع.
/// ملكية قابلة للكتابة حتى يربطه Dapper مباشرة بلا اعتماد على ترتيب الأعمدة.</summary>
public sealed class PayrollPaymentBalance
{
    public Guid EmployeeId { get; set; }
    public decimal NetAmount { get; set; }
}
