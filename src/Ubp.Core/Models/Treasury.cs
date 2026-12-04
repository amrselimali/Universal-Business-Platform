namespace Ubp.Core.Models;

public static class TreasuryTypes
{
    public const string Cash = "cash";
    public const string Bank = "bank";
    public const string Wallet = "wallet";
}

/// <summary>أين يُحمَّل عجز الشفت عند اعتماد المراجعة — 0243.</summary>
public static class TreasuryShortageChargeModes
{
    /// <summary>على حساب جزاءات الموظفين الافتراضي — يدخل دورة الجزاءات.</summary>
    public const string Penalty = "penalty";
    /// <summary>على حساب آخر من شجرة الحسابات — قيد محاسبي فقط، بلا دورة جزاءات.</summary>
    public const string Account = "account";
}

public static class PaymentMethodTypes
{
    public const string Cash = "cash";
    public const string Card = "card";
    public const string Wallet = "wallet";
    public const string Cheque = "cheque";
    public const string Transfer = "transfer";
}

public static class VoucherTypes
{
    public const string Receipt = "receipt";
    public const string Payment = "payment";
    public const string Transfer = "transfer";

    public static bool IsValid(string? value) =>
        value is Receipt or Payment or Transfer;

    /// <summary>بادئة الترقيم في document_sequences لكل نوع سند.</summary>
    public static string SequenceName(string voucherType) => voucherType switch
    {
        Payment => "PAY",
        Transfer => "TRF",
        _ => "RCV"
    };
}

public static class VoucherReceiptTypes
{
    public const string Original = "ORIGINAL";
    public const string Reversal = "REVERSAL";
    public const string Adjusted = "ADJUSTED";
    /// <summary>إيصال دفعة مقدمة (شفت دكتور خارجي) — يُعامَل كإيصال قبض عادي في شاشات POS.</summary>
    public const string Advance = "ADVANCE";
}

public static class VoucherStatuses
{
    public const string Draft = "draft";
    public const string Posted = "posted";
    public const string Cancelled = "cancelled";
    public const string Reversed = "reversed";

    public static bool IsValid(string? value) =>
        value is Draft or Posted or Cancelled or Reversed;
}

public static class ShiftStatuses
{
    public const string Open = "open";
    public const string Closed = "closed";
    public const string Reopened = "reopened";
}

public sealed class Treasury
{
    public Guid Id { get; set; }
    /// <summary>الفرع المالك (يُستخدم للمحاسبة والوردية) — 0093/0107.</summary>
    public Guid BranchId { get; set; }
    /// <summary>true = خزينة الشركة تظهر وتُستخدم في كل الفروع — 0107.</summary>
    public bool IsCompanyWide { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string TreasuryType { get; set; } = TreasuryTypes.Cash;
    public Guid AccountId { get; set; }
    /// <summary>حساب ترحيل زيادة/عجز هذه الخزينة عند اعتماد المحاسب (0076).</summary>
    public Guid? OverShortAccountId { get; set; }
    /// <summary>
    /// عجز الشفت يُحمَّل على **حساب سلف العاملين** من إعدادات الحسابات (الافتراضي true)،
    /// وإن كان false يُحمَّل على <see cref="OverShortAccountId"/> — 0235.
    /// </summary>
    public bool OverShortUseAdvancesAccount { get; set; } = true;
    /// <summary>
    /// أين يُحمَّل عجز الشفت عند اعتماد المراجعة: "penalty" على حساب جزاءات
    /// الموظفين الافتراضي (يدخل دورة الجزاءات)، أو "account" على حساب آخر — 0243.
    /// </summary>
    public string ShortageChargeMode { get; set; } = TreasuryShortageChargeModes.Penalty;
    /// <summary>الحساب الآخر الذي يُحمَّل عليه العجز عند اختيار وضع "account" — 0243.</summary>
    public Guid? ShortageOtherAccountId { get; set; }
    /// <summary>نسبة عمولة التحصيل المحمَّلة على العميل (0081/0093).</summary>
    public decimal CollectionFeePercent { get; set; }
    /// <summary>حساب ترحيل عمولة التحصيل المحمَّلة على العميل (0081/0093).</summary>
    public Guid? CollectionFeeAccountId { get; set; }
    /// <summary>نسبة عمولة التحصيل المحمَّلة من مزود الخدمة (0093).</summary>
    public decimal ProviderFeePercent { get; set; }
    /// <summary>عمولة ثابتة محمَّلة من مزود الخدمة (0093).</summary>
    public decimal ProviderFeeAmount { get; set; }
    /// <summary>حساب ترحيل عمولة مزود الخدمة (0093).</summary>
    public Guid? ProviderFeeAccountId { get; set; }
    /// <summary>الخزينة يتم متابعتها في الشفت (رصيدها = أول مدة عند فتح الشفت) — 0093.</summary>
    public bool FollowInShift { get; set; } = true;
    /// <summary>فروع إضافية مرتبطة بالخزينة بجانب الفرع المالك — 0238.
    /// Guid[] (وليس IReadOnlyList) لأن Dapper/Npgsql يحوّل عمود uuid[] إلى Guid[]
    /// مباشرة، بينما يفشل في تحويله إلى IReadOnlyList عند القراءة.</summary>
    public Guid[] LinkedBranchIds { get; set; } = Array.Empty<Guid>();
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public decimal OpeningBalance { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>الخزينة الرئيسية (واحدة على مستوى الشركة) — الترحيل 0048.</summary>
    public bool IsMain { get; set; }

    public string DisplayName(bool english) =>
        english && !string.IsNullOrWhiteSpace(NameEn) ? NameEn! : NameAr;
}

public sealed class TreasuryInput
{
    /// <summary>الفرع المالك (إلزامي حتى للخزينة العامة لأغراض المحاسبة).</summary>
    public Guid BranchId { get; set; }
    /// <summary>true = خزينة الشركة تظهر وتُستخدم في كل الفروع — 0107.</summary>
    public bool IsCompanyWide { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string TreasuryType { get; set; } = TreasuryTypes.Cash;
    public Guid AccountId { get; set; }
    /// <summary>حساب زيادة/عجز الخزينة (اختياري) — يُستخدم عند ترحيل فرق الشفت.</summary>
    public Guid? OverShortAccountId { get; set; }
    /// <summary>تحميل عجز الشفت على حساب سلف العاملين (افتراضي) بدل الحساب المختار — 0235.</summary>
    public bool OverShortUseAdvancesAccount { get; set; } = true;
    /// <summary>
    /// أين يُحمَّل عجز الشفت عند اعتماد المراجعة: "penalty" على حساب جزاءات
    /// الموظفين الافتراضي (يدخل دورة الجزاءات)، أو "account" على حساب آخر — 0243.
    /// </summary>
    public string ShortageChargeMode { get; set; } = TreasuryShortageChargeModes.Penalty;
    /// <summary>الحساب الآخر الذي يُحمَّل عليه العجز عند اختيار وضع "account" — 0243.</summary>
    public Guid? ShortageOtherAccountId { get; set; }
    /// <summary>نسبة عمولة التحصيل المحمَّلة على العميل (0081/0093).</summary>
    public decimal CollectionFeePercent { get; set; }
    /// <summary>حساب ترحيل عمولة التحصيل المحمَّلة على العميل (0081/0093).</summary>
    public Guid? CollectionFeeAccountId { get; set; }
    /// <summary>نسبة عمولة التحصيل المحمَّلة من مزود الخدمة (0093).</summary>
    public decimal ProviderFeePercent { get; set; }
    /// <summary>عمولة ثابتة محمَّلة من مزود الخدمة (0093).</summary>
    public decimal ProviderFeeAmount { get; set; }
    /// <summary>حساب ترحيل عمولة مزود الخدمة (0093).</summary>
    public Guid? ProviderFeeAccountId { get; set; }
    /// <summary>متابعة الخزينة في الشفت (0093).</summary>
    public bool FollowInShift { get; set; } = true;
    /// <summary>فروع إضافية مرتبطة بالخزينة بجانب الفرع المالك — 0238.</summary>
    public IReadOnlyList<Guid> LinkedBranchIds { get; set; } = Array.Empty<Guid>();
    public decimal OpeningBalance { get; set; }
}

public sealed class TreasuryMethod
{
    public Guid Id { get; set; }
    public Guid TreasuryId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string MethodType { get; set; } = PaymentMethodTypes.Cash;
    public Guid? ClearingAccountId { get; set; }
    public Guid? FeeAccountId { get; set; }
    public decimal FeePercent { get; set; }
    public decimal FeeFixed { get; set; }
    public bool RequiresReference { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>طريقة الدفع متابَعة في الشفت (تظهر أرصدتها في شاشة فتح الشفت) — 0075.</summary>
    public bool FollowInShift { get; set; } = true;
    public string? TreasuryName { get; set; }
}

public sealed class TreasuryMethodInput
{
    public Guid TreasuryId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string MethodType { get; set; } = PaymentMethodTypes.Cash;
    public Guid? ClearingAccountId { get; set; }
    public Guid? FeeAccountId { get; set; }
    public decimal FeePercent { get; set; }
    public decimal FeeFixed { get; set; }
    public bool RequiresReference { get; set; }
    /// <summary>متابعة طريقة الدفع في الشفت (افتراضي: نعم) — 0075.</summary>
    public bool FollowInShift { get; set; } = true;
}

public sealed class Voucher
{
    public Guid Id { get; set; }
    public string VoucherType { get; set; } = VoucherTypes.Receipt;
    public Guid BranchId { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public string Status { get; set; } = VoucherStatuses.Draft;
    public string? PartyType { get; set; }
    public string? PartyName { get; set; }
    public Guid? PartyId { get; set; }
    public Guid TreasuryId { get; set; }
    public string? TreasuryCode { get; set; }
    public string? TreasuryName { get; set; }
    public Guid? ToTreasuryId { get; set; }
    public string? ToTreasuryCode { get; set; }
    public string? ToTreasuryName { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal FeeTotal { get; set; }
    public string ReceiptType { get; set; } = VoucherReceiptTypes.Original;
    public bool IsReversed { get; set; }
    public Guid? ParentReceiptId { get; set; }
    public Guid? ShiftId { get; set; }
    public bool ShiftOpen { get; set; }
    public DateTimeOffset? ReversedAt { get; set; }
    public Guid? JournalEntryId { get; set; }
    public string? JournalNo { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    public int Version { get; set; } = 1;
    public List<VoucherLine> Lines { get; set; } = new();

    /// <summary>سطور جدول الإيصال (خدمات/حجوزات) — 0095.</summary>
    public List<ReceiptLineDisplay> DisplayLines { get; set; } = new();
    /// <summary>true = إيصال سداد خدمات محجوزة (جدول حجوزات) بدل جدول البيع — 0095.</summary>
    public bool IsCollectionReceipt { get; set; }
    /// <summary>true = إيصال تسوية حساب عميل (خدمات مستهلكة/متبقية وقيمة مستردة) — 0096.</summary>
    public bool IsSettlementReceipt { get; set; }
    /// <summary>true = إيصال دفعة مقدمة (شفت دكتور خارجي) يُعرض كإيصال تحصيل عادي.</summary>
    public bool IsAdvanceReceipt { get; set; }
    public List<BookingSettlementReceiptLine> SettlementLines { get; set; } = new();
    /// <summary>اسم منشئ الإيصال لعرضه في إيصال تسوية الحساب.</summary>
    public string? CreatedByName { get; set; }
    /// <summary>إجمالي القيمة المستحقة (قبل الضريبة وقبل العمولة) — 0095.</summary>
    public decimal DueTotal { get; set; }
    /// <summary>إجمالي الضريبة — 0095.</summary>
    public decimal TaxTotal { get; set; }
    /// <summary>المسدد سابقًا على الحجوزات قبل هذا الإيصال — 0095.</summary>
    public decimal PaidBefore { get; set; }
    /// <summary>
    /// إجمالي المستحق = إجمالي القيمة المستحقة + الضريبة − المسدد سابقًا + عمولة التحصيل — 0095.
    /// </summary>
    public decimal GrandDue => Math.Round(DueTotal + TaxTotal - PaidBefore + FeeTotal, 2,
        MidpointRounding.AwayFromZero);
    /// <summary>المسدد في هذا الإيصال — 0095.</summary>
    public decimal PaidAmount => TotalAmount;
    /// <summary>المتبقي بعد هذا الإيصال — 0095.</summary>
    public decimal RemainingDue { get; set; }

    public bool IsDraft => Status == VoucherStatuses.Draft;
    public bool IsPosted => Status == VoucherStatuses.Posted;

    /// <summary>المبلغ الصافي الذي دخل/خرج فعلياً من الخزينة بعد المصاريف.</summary>
    public decimal NetAmount => Math.Round(TotalAmount - FeeTotal, 2, MidpointRounding.AwayFromZero);
}

/// <summary>سطر جدول إيصال القبض: خدمة/حجز بكميته وسعره وقيمته — 0095.</summary>
public sealed class ReceiptLineDisplay
{
    /// <summary>نص الخلية الأولى: الخدمة (وحدها للبيع) أو «رقم الحجز — الخدمة — سعر الوحدة» للسداد.</summary>
    public string Description { get; set; } = "";
    public string? ServiceName { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Value { get; set; }
}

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
    public List<VoucherLineInput> Lines { get; set; } = new();
}

/// <summary>رصيد حساب وسيط (بطاقات/محافظ/شيكات) قبل تسويته إلى البنك أو الخزينة.</summary>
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

/// <summary>مستند تجاري مفتوح (له رصيد غير مخصص) لقائمة التخصيص.</summary>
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
