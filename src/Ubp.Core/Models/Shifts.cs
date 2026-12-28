namespace Ubp.Core.Models;

public static class ShiftReviewStatuses
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Reviewed = "reviewed";

    /// <summary>
    /// علامات Audit تظهر في أي شفت مغلق فعلياً لمن له صلاحيتها، حتى لو
    /// كانت قيمة مراجعته قديمة/فارغة (none) من قبل دورة المراجعة الحالية؛
    /// المفتوح — ومنه المعاد فتحه — لا تظهر فيه أبداً.
    /// </summary>
    public static bool IsAuditVisible(string? status, string? reviewStatus) =>
        status == ShiftStatuses.Closed;

    /// <summary>
    /// التعديل مسموح في المغلق ما لم تُعتمد مراجعته؛ الاعتماد وحده يقفل
    /// العلامات مع بقائها ظاهرة بحالتها.
    /// </summary>
    public static bool IsAuditEditable(string? status, string? reviewStatus) =>
        status == ShiftStatuses.Closed && reviewStatus != Reviewed;
}

public static class ShiftTypes
{
    public const string Normal = "normal";
    public const string ExternalDoctor = "external_doctor";
}

public static class ShiftSettlementModes
{
    public const string Doctor = "doctor";
    public const string Treasury = "treasury";
    public const string Mixed = "mixed";
}

public sealed class Shift
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public Guid? TreasuryId { get; set; }
    public string? TreasuryCode { get; set; }
    public string? TreasuryName { get; set; }
    public Guid UserId { get; set; }
    public string? Username { get; set; }
    public string Code { get; set; } = "";
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    /// <summary>مستخدم إقفال الشفت (يُستخدم في اسم ملف تصدير PDF) — 0094.</summary>
    public Guid? ClosedBy { get; set; }
    public string? ClosedByName { get; set; }
    public decimal OpeningCash { get; set; }
    public decimal CarriedBalance { get; set; }
    public decimal ReviewBalance { get; set; }
    public decimal MeterBalance { get; set; }
    public decimal ExpectedCash { get; set; }
    public decimal? CountedCash { get; set; }
    public decimal? Variance { get; set; }
    /// <summary>إجمالي تحصيلات الشفت: كل سندات القبض الصادرة خلالها أياً كان نوع الخزينة.</summary>
    public decimal ReceiptsTotal { get; set; }
    /// <summary>مجموع أرصدة الخزائن المسجّلة في الشفت.</summary>
    public decimal TreasuryBalance { get; set; }
    public string Status { get; set; } = ShiftStatuses.Open;
    public string? Notes { get; set; }
    public DateTimeOffset? ReopenedAt { get; set; }
    public string? ReopenReason { get; set; }
    public string ReviewStatus { get; set; } = ShiftReviewStatuses.None;
    public bool AutoClosed { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    /// <summary>نوع الشفت: عادي أو دكتور خارجي.</summary>
    public string ShiftType { get; set; } = ShiftTypes.Normal;
    public Guid? ExternalDoctorCustomerId { get; set; }
    public string? ExternalDoctorCustomerName { get; set; }
    public Guid? SettlementVoucherId { get; set; }
    public decimal SettlementAmount { get; set; }
    public decimal SettlementTreasuryAmount { get; set; }
    public string? SettlementMode { get; set; }
    public bool IsExternalDoctor => ShiftType == ShiftTypes.ExternalDoctor;
    public List<ShiftDenomination> Denominations { get; set; } = new();
    /// <summary>أرصدة الخزائن المتابَعة في الشفت (اسم وحدث رصيد) — 0097.</summary>
    public List<ShiftTreasuryBalance> TreasuryBalances { get; set; } = new();
    /// <summary>قراءات عدادات أجهزة الشفت (كل جهاز عمود مستقل) — 0097.</summary>
    public List<ShiftMeterBalance> MeterBalances { get; set; } = new();

    public bool IsOpen => Status == ShiftStatuses.Open;
    public bool IsPendingReview => ReviewStatus == ShiftReviewStatuses.Pending;
}

public sealed class ShiftInput
{
    public Guid BranchId { get; set; }
    public string? Notes { get; set; }
    /// <summary>الوضع الافتراضي غير مفعل: يجب اختيار واحد فقط (عادي أو دكتور خارجي).</summary>
    public bool NormalShift { get; set; }
    public bool ExternalDoctorShift { get; set; }
    /// <summary>العميل المربوط بالشفت عند اختيار شفت دكتور خارجي.</summary>
    public Guid? ExternalDoctorCustomerId { get; set; }
}

public sealed class ShiftSettlementInput
{
    /// <summary>doctor = كل الفرق على حساب الدكتور، treasury = خزينة، mixed = جزء خزينة والباقي دكتور.</summary>
    public string Mode { get; set; } = ShiftSettlementModes.Doctor;
    public Guid? TreasuryId { get; set; }
    /// <summary>الجزء المسدد من الخزينة (للـ mixed أو treasury).</summary>
    public decimal TreasuryAmount { get; set; }
}

public sealed class ExternalDoctorSettlementPreview
{
    public Guid ShiftId { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public decimal Revenues { get; set; }
    public decimal Collections { get; set; }
    /// <summary>إيرادات − تحصيلات (موجب = مطلوب تحصيله، سالب = مسترد).</summary>
    public decimal Amount { get; set; }
    public bool RequiresDecision => Amount != 0;
    /// <summary>طريقة التسوية المحفوظة عند إقفال الشفت (فارغة قبل الإقفال) — لعرضها معطّلة في الشفت المقفول.</summary>
    public string? SavedMode { get; set; }
    /// <summary>الجزء الخزيني المحفوظ عند الإقفال (صفر في التسوية على حساب الدكتور).</summary>
    public decimal SavedTreasuryAmount { get; set; }
    /// <summary>خزينة سند التسوية المحفوظة عند الإقفال، لعرضها كما اختيرت في الشفت المقفول.</summary>
    public Guid? SavedTreasuryId { get; set; }
}

/// <summary>صف معاينة إصلاح تخصيص تسوية شفت دكتور خارجي قديم — 0321.</summary>
public sealed class ExternalDoctorSettlementRepairRow
{
    public Guid ShiftId { get; set; }
    public string ShiftCode { get; set; } = "";
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public decimal Revenues { get; set; }
    public decimal AdvanceUnallocated { get; set; }
    public decimal SettlementAmount { get; set; }
    public decimal SettlementUnallocated { get; set; }
    public decimal ExecutedDue { get; set; }
    public decimal AllocatableAmount { get; set; }
    /// <summary>حصة الدكتور غير المستحقة التي ستُغلق (لا دفعة ولا مصدر ناقص) — 0324.</summary>
    public decimal ClosureAmount { get; set; }
    public bool IsEligible { get; set; }
    /// <summary>مفتاح سبب الاستثناء/الحالة لترجمته في الشاشة.</summary>
    public string ReasonCode { get; set; } = "";
    public List<ExternalDoctorSettlementRepairDetail> Details { get; set; } = new();
}

/// <summary>تفصيل حجز واحد في معاينة إصلاح تسوية الدكتور الخارجي — 0324.</summary>
public sealed class ExternalDoctorSettlementRepairDetail
{
    public Guid BookingId { get; set; }
    public string BookingNo { get; set; } = "";
    /// <summary>قيمة المنفذ الإجمالية بسعر الحجز (350 في حالة BK-2026-000034).</summary>
    public decimal GrossExecutedValue { get; set; }
    /// <summary>التنفيذ الفعّال/إيراد المركز الصحيح (122.50 في الحالة نفسها).</summary>
    public decimal EffectiveNetAmount { get; set; }
    public decimal PaidBefore { get; set; }
    public decimal DoctorAllocatedBefore { get; set; }
    public decimal SettledAmount { get; set; }
    public decimal ExistingClosureAmount { get; set; }
    public decimal DueBefore { get; set; }
    public decimal AllocatableAmount { get; set; }
    /// <summary>باقي قيمة الحجز غير المستحق على الدكتور ويُغلق كحصة — 0324.</summary>
    public decimal ClosureAmount { get; set; }
    public decimal DueAfter { get; set; }
    public string ReasonCode { get; set; } = "";
}

public sealed class ExternalDoctorSettlementRepairResult
{
    public int ShiftsApplied { get; set; }
    public int AllocationsCreated { get; set; }
    public decimal AllocatedAmount { get; set; }
    public decimal ClosedAmount { get; set; }
    public int Exceptions { get; set; }
}

/// <summary>
/// صف معاينة إصلاح تخصيص إيصال تحصيل قديم تجاوز مجموع تخصيصاته
/// (حجوزات وفواتير) صافي السند — يُعرض قبل التنفيذ ولا يُنفَّذ إلا
/// باختياره، وسند شفت مقفول معتمد نهائياً يظهر غير قابل للإصلاح.
/// </summary>
public sealed class ReceiptAllocationRepairRow
{
    public Guid VoucherId { get; set; }
    public string VoucherNo { get; set; } = "";
    public Guid BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public Guid? ShiftId { get; set; }
    public string? ShiftCode { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal FeeTotal { get; set; }
    /// <summary>صافي السند = الإجمالي − عمولة العميلة، وهو سقف التخصيص.</summary>
    public decimal NetAmount { get; set; }
    public decimal AllocatedBefore { get; set; }
    public decimal AllocatedAfter { get; set; }
    public decimal ExcessAmount => AllocatedBefore - AllocatedAfter;
    public bool IsEligible { get; set; }
    public string ReasonCode { get; set; } = "";
    public List<ReceiptAllocationRepairDetail> Details { get; set; } = new();
}

public sealed class ReceiptAllocationRepairDetail
{
    /// <summary>booking أو invoice.</summary>
    public string Kind { get; set; } = "";
    public string TargetNo { get; set; } = "";
    public decimal AmountBefore { get; set; }
    public decimal AmountAfter { get; set; }
}

public sealed class ReceiptAllocationRepairResult
{
    public int VouchersApplied { get; set; }
    public decimal AllocatedBefore { get; set; }
    public decimal AllocatedAfter { get; set; }
    public decimal ExcessRemoved => AllocatedBefore - AllocatedAfter;
    public int Exceptions { get; set; }
}

public sealed class ShiftOpeningBalances
{
    public Guid BranchId { get; set; }
    /// <summary>الرصيد المرحل من حسابات خزائن الفرع في الأستاذ العام (كل الخزائن).</summary>
    public decimal CarriedFromAccounts { get; set; }
    /// <summary>قيمة تسجيلات الشفتات المرحّلة للمراجعة لدى المحاسب (مسودات لم تُرحَّل بعد).</summary>
    public decimal PendingReview { get; set; }
    /// <summary>إجمالي قراءات عدادات الأجهزة للفرع.</summary>
    public decimal MeterBalance { get; set; }
    public int PendingReviewShifts { get; set; }
    /// <summary>الخزائن وطرق الدفع المعلَّمة «يتم متابعتها في الشفت» مع أرصدتها.</summary>
    public List<ShiftTreasuryRow> Treasuries { get; set; } = new();
    /// <summary>عدادات أجهزة الفرع — كل جهاز صف مستقل حتى لو كان بصفر.</summary>
    public List<ShiftMeterRow> Meters { get; set; } = new();

    /// <summary>الرصيد الافتتاحي = مجموع أرصدة الخزائن المتابَعة في الشفت.</summary>
    public decimal OpeningCash { get; set; }
}

public sealed class ShiftTreasuryRow
{
    public Guid TreasuryId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string TreasuryType { get; set; } = TreasuryTypes.Cash;
    /// <summary>الرصيد من القيود المرحّلة لحساب الخزينة في فرعها.</summary>
    public decimal PostedBalance { get; set; }
    /// <summary>حركات مسودة ما زالت تحت المراجعة (غير مرحّلة).</summary>
    public decimal UnpostedBalance { get; set; }
    public List<ShiftMethodRow> Methods { get; set; } = new();

    public decimal Total =>
        Math.Round(PostedBalance + UnpostedBalance, 2, MidpointRounding.AwayFromZero);
}

public sealed class ShiftMethodRow
{
    public Guid MethodId { get; set; }
    public Guid TreasuryId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string MethodType { get; set; } = PaymentMethodTypes.Cash;
    public bool FollowInShift { get; set; }
}

public sealed class ShiftMeterRow
{
    public Guid AssetId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? MeterType { get; set; }
    public decimal Value { get; set; }
}

public sealed class ShiftCashCount
{
    public Guid Id { get; set; }
    public Guid ShiftId { get; set; }
    public Guid TreasuryId { get; set; }
    public string TreasuryCode { get; set; } = "";
    public string TreasuryName { get; set; } = "";
    public string TreasuryType { get; set; } = TreasuryTypes.Cash;
    /// <summary>
    /// الخزينة متابَعة في الشفت — أول المدة في عدّ النقدية صفر إن لم تكن متابَعة
    /// (الحركة والمتوقع = 0 + الحركة كما هما)؛ القيمة المخزّنة opening_cash لا تُمسّ.
    /// </summary>
    public bool FollowInShift { get; set; } = true;
    public decimal OpeningCash { get; set; }
    /// <summary>
    /// حركة اليوم المعروضة في عدّ النقدية = صافي الحركة النقدية الفعلي للخزينة
    /// (تحصيلات − مصروفات − تحويلات − تسليم نقدية − سلف)، فهي نفس حركة «النقد المتوقع».
    /// </summary>
    public decimal Movement { get; set; }
    public decimal ExpectedCash { get; set; }
    public decimal? CountedCash { get; set; }
    public decimal? Variance { get; set; }
    public string Status { get; set; } = ShiftCashCountStatuses.Open;
    // ---- علامة Audit (0317): الهوية خزينة+فرع+شفت ----
    public bool AuditMarked { get; set; }
    public string? AuditMarkedByName { get; set; }
    public DateTimeOffset? AuditMarkedAt { get; set; }
}

public static class ShiftCashCountStatuses
{
    public const string Open = "open";
    public const string Draft = "draft";
    public const string Posted = "posted";
}

public sealed class ShiftCashCountInput
{
    public Guid TreasuryId { get; set; }
    public decimal CountedCash { get; set; }
}

public sealed class ShiftDenominationInput
{
    public decimal Denomination { get; set; }
    public int Count { get; set; }
}

public sealed class ShiftDenomination
{
    public Guid Id { get; set; }
    public decimal Denomination { get; set; }
    public int Count { get; set; }
    public decimal Total => Math.Round(Denomination * Count, 2, MidpointRounding.AwayFromZero);
}

public sealed partial class ShiftReport
{
    public Shift Shift { get; set; } = new();
    /// <summary>علامات Audit ظاهرة: صلاحيتها موجودة والشفت مغلق تحت المراجعة أو معتمدها — 0317.</summary>
    public bool CanAudit { get; set; }
    /// <summary>زر تسوية فرق العدّاد ظاهر: صاحب إحدى صلاحيات حفظ التسوية الثلاث — 0355.</summary>
    public bool CanSettleMeterDifference { get; set; }
    /// <summary>التحصيلات والإيرادات في جدول واحد مرتب بالعميل (0077).</summary>
    public List<ShiftCollectionRow> Lines { get; set; } = new();
    /// <summary>
    /// الخدمات المحجوزة غير المسددة (0281) — تُعرض في قسم الملاحظات أسفل التقرير،
    /// غير قابلة للتعديل، وتُجمَّد مع الإغلاق المبدئي.
    /// </summary>
    public List<ShiftUnpaidServiceRow> UnpaidServices { get; set; } = new();
    /// <summary>عدد عملاء بلا متابعة أو حجز مستقبلي (يُعرض عدداً فقط) — 0094.</summary>
    public int IdleCustomersCount { get; set; }
    // ---- علامة Audit على سطر العملاء الخاملين نفسه (0357) ----
    public bool IdleCustomersAuditMarked { get; set; }
    public string? IdleCustomersAuditMarkedByName { get; set; }
    public DateTimeOffset? IdleCustomersAuditMarkedAt { get; set; }
    /// <summary>عدد حجوزات الغد المؤكدة فقط (يُعرض عدداً فقط) — 0094.</summary>
    public int TomorrowBookingsCount { get; set; }
    /// <summary>عدد حجوزات الغد غير المؤكدة (باستثناء الملغى/المنتهي) — 0095.</summary>
    public int TomorrowBookingsUnconfirmedCount { get; set; }
    // ---- علامتا Audit على سطري حجوزات اليوم التالي (0357) ----
    public bool TomorrowBookingsConfirmedAuditMarked { get; set; }
    public string? TomorrowBookingsConfirmedAuditMarkedByName { get; set; }
    public DateTimeOffset? TomorrowBookingsConfirmedAuditMarkedAt { get; set; }
    public bool TomorrowBookingsUnconfirmedAuditMarked { get; set; }
    public string? TomorrowBookingsUnconfirmedAuditMarkedByName { get; set; }
    public DateTimeOffset? TomorrowBookingsUnconfirmedAuditMarkedAt { get; set; }
    public List<ShiftAppointmentRow> TomorrowAppointments { get; set; } = new();
    /// <summary>عدّ النقدية لكل خزينة (مسودة حتى اعتماد المحاسب) — 0076.</summary>
    public List<ShiftCashCount> CashCounts { get; set; } = new();
    /// <summary>حركة عدادات الأجهزة في الشفت (أول المدة/المستهلك/آخر المدة/الفعلي/الفرق) — 0077.</summary>
    public List<ShiftMeterMovementRow> Meters { get; set; } = new();
    /// <summary>المصروفات التشغيلية المسجلة خلال الشفت — 0078.</summary>
    public List<ShiftExpenseRow> Expenses { get; set; } = new();
    public decimal ExpensesTotal =>
        Math.Round(Expenses.Sum(e => e.Amount), 2, MidpointRounding.AwayFromZero);

    public string? Notes { get; set; }
    /// <summary>لقطة التقرير المثبتة المعروضة (0345): وقت تثبيتها ومصدرها
    /// (close/review/legacy_first_open/repair/review_edit) وجيلها — فارغة للمفتوح الحي.</summary>
    public DateTimeOffset? SnapshotCapturedAt { get; set; }
    public string? SnapshotSource { get; set; }
    public int? SnapshotGeneration { get; set; }

    public decimal CollectionsTotal =>
        Math.Round(Lines.Sum(l => l.Collected), 2, MidpointRounding.AwayFromZero);
    public decimal RevenuesTotal =>
        Math.Round(Lines.Sum(l => l.Revenue), 2, MidpointRounding.AwayFromZero);
    /// <summary>إجمالي البلصات: مجموع عمود البلصات في سطور التقرير.</summary>
    public decimal MeterUnitsTotal =>
        Math.Round(Lines.Sum(l => l.MeterUnits), 2, MidpointRounding.AwayFromZero);
}

public sealed class ShiftReportLine
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    public string? PartyName { get; set; }
    public string? Description { get; set; }
    public string Status { get; set; } = "draft";
    public decimal Amount { get; set; }
}

public sealed class ShiftMovementLine
{
    public string? DocNo { get; set; }
    public string DocType { get; set; } = "";
    public DateTime DocDate { get; set; }
    public string? TreasuryName { get; set; }
    public string? ToTreasuryName { get; set; }
    public string Status { get; set; } = "draft";
    public string? PartyName { get; set; }
    public decimal Amount { get; set; }
    public bool Inflow { get; set; }
}

public sealed class ShiftCustomerRow
{
    public Guid CustomerId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? Phone { get; set; }
    public DateTimeOffset? LastActivityAt { get; set; }
    public string? LastActivity { get; set; }
}

public sealed class ShiftBookingRow
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public string? CustomerName { get; set; }
    public DateTime BookingDate { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public string Status { get; set; } = "";
    public decimal TotalAmount { get; set; }
    public string? EmployeeName { get; set; }
}

public sealed class ShiftAppointmentRow
{
    public Guid Id { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>معرف الموظف — تقنيع اللقطة بمعرفه لا باسمه.</summary>
    public Guid? EmployeeId { get; set; }
    public string? CustomerName { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string Status { get; set; } = "";
    // ---- علامة Audit (0357): الهوية موعد+شفت ----
    public bool AuditMarked { get; set; }
    public string? AuditMarkedByName { get; set; }
    public DateTimeOffset? AuditMarkedAt { get; set; }
}
