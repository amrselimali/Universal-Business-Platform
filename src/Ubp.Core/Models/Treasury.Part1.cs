namespace Ubp.Core.Models;

public sealed class VoucherLine
{
    public Guid Id { get; set; }
    public int LineNo { get; set; }
    public Guid TreasuryMethodId { get; set; }
    public string MethodCode { get; set; } = "";
    public string MethodName { get; set; } = "";
    public string MethodType { get; set; } = PaymentMethodTypes.Cash;
    public decimal Amount { get; set; }
    public decimal FeeAmount { get; set; }
    public string? Reference { get; set; }
}

public sealed class VoucherAllocation
{
    public Guid Id { get; set; }
    public Guid SourceVoucherId { get; set; }
    public Guid TargetDocumentId { get; set; }
    public string? TargetDocNo { get; set; }
    public DateTime? TargetDate { get; set; }
    public decimal Amount { get; set; }
}

public sealed class VoucherLineInput
{
    public Guid TreasuryMethodId { get; set; }
    public decimal Amount { get; set; }

    /// <summary>null = يُحسب تلقائياً من إعدادات طريقة الدفع (نسبة + مبلغ ثابت).</summary>
    public decimal? FeeAmount { get; set; }
    public string? Reference { get; set; }
}

public sealed class VoucherInput
{
    public string VoucherType { get; set; } = VoucherTypes.Receipt;
    /// <summary>نوع الإيصال (ORIGINAL/ADVANCE…)؛ null = ORIGINAL.</summary>
    public string? ReceiptType { get; set; }
    public Guid BranchId { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public string? PartyName { get; set; }
    public Guid TreasuryId { get; set; }
    public Guid? ToTreasuryId { get; set; }
    public string? Notes { get; set; }
    /// <summary>عملية فائتة: الشفت المغلق تحت المراجعة المستهدف صراحةً (0380).</summary>
    public Guid? MissedShiftId { get; set; }
    /// <summary>سبب الإضافة الفائتة الإلزامي، يوثق في سجل الأنشطة (0380).</summary>
    public string? MissedReason { get; set; }
    public List<VoucherLineInput> Lines { get; set; } = new();
}

public sealed class ClearingBalance
{
    public Guid AccountId { get; set; }
    /// <summary>هل الحساب مكوَّد كحساب وسيط في إحدى طرق الدفع؟</summary>
    public bool IsClearing { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }

    public decimal Balance => Math.Round(Debit - Credit, 2, MidpointRounding.AwayFromZero);
}

public sealed class OpenDocument
{
    public Guid Id { get; set; }
    public string DocType { get; set; } = "";
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public decimal Total { get; set; }
    public decimal AllocatedTotal { get; set; }

    public decimal Balance => Math.Round(Total - AllocatedTotal, 2, MidpointRounding.AwayFromZero);
}
