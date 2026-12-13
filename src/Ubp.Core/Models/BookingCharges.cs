namespace Ubp.Core.Models;

/// <summary>
/// تحميل جلسة محجوزة على موظف / على حساب (0283): مصدر سداد غير نقدي للخدمات المحجوزة
/// بجانب الخزينة. قيد واحد مدين حساب الموظف/الحساب المختار ودائن ذمم العميل بنفس
/// <c>customer_id</c> — بلا إيراد وبلا خزينة. سطر السداد (<c>booking_payments</c>) ينقص
/// مستحق العميل فورًا، والقيد يبقى مسودة مربوطة بالشفت المفتوح حتى اعتماد المراجعة،
/// وعندها فقط يُنشأ صف خصم المرتب (لتحميل الموظف) فيُخصم مرة واحدة.
/// </summary>
public static class BookingChargeKinds
{
    public const string Employee = "employee";
    public const string Account = "account";

    public static readonly string[] All = { Employee, Account };
}

/// <summary>نوع حساب الموظف المحمَّل عليه — يحدد الحساب المدين الافتراضي.</summary>
public static class EmployeeChargeTypes
{
    /// <summary>جلسات موظفين — الحساب الافتراضي employee_sessions.</summary>
    public const string EmployeeSessions = "employee_sessions";
    /// <summary>علاجي — الحساب الافتراضي employee_treatment (يرجع لجزاءات الموظفين).</summary>
    public const string Treatment = "treatment";
    /// <summary>جزائي — الحساب الافتراضي employee_penalties.</summary>
    public const string Penalty = "penalty";

    public static readonly string[] All = { EmployeeSessions, Treatment, Penalty };
}

public static class BookingChargeStatuses
{
    public const string Draft = "draft";
    public const string Posted = "posted";
    public const string Cancelled = "cancelled";
}

public sealed class BookingCharge
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public Guid ShiftId { get; set; }
    public Guid BookingId { get; set; }
    public Guid? BookingLineId { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? BookingNo { get; set; }
    public string? DocNo { get; set; }
    public DateTime DocDate { get; set; }
    /// <summary>employee / account — انظر <see cref="BookingChargeKinds"/>.</summary>
    public string ChargeKind { get; set; } = BookingChargeKinds.Employee;
    public Guid? EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>employee_sessions / treatment / penalty — لتحميل الموظف فقط.</summary>
    public string? EmployeeChargeType { get; set; }
    /// <summary>لقطة الحساب المدين وقت التحميل.</summary>
    public Guid DebitAccountId { get; set; }
    public string? DebitAccountName { get; set; }
    /// <summary>لقطة الحساب الدائن (ذمم العميل) وقت التحميل.</summary>
    public Guid CreditAccountId { get; set; }
    public decimal Amount { get; set; }
    public Guid? JournalEntryId { get; set; }
    /// <summary>صف خصم المرتب المنشأ عند اعتماد الشفت (تحميل موظف مرحّل فقط).</summary>
    public Guid? PenaltyId { get; set; }
    /// <summary>draft = مسودة قابلة للتعديل حتى اعتماد الشفت، posted = مرحّلة.</summary>
    public string Status { get; set; } = BookingChargeStatuses.Draft;
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>طلب تحميل (إنشاء/تعديل مسودة). العميل يُشتق من الحجز خادميًا.</summary>
public sealed class BookingChargeInput
{
    public Guid BranchId { get; set; }
    public Guid BookingId { get; set; }
    public Guid? BookingLineId { get; set; }
    /// <summary>employee / account.</summary>
    public string ChargeKind { get; set; } = BookingChargeKinds.Employee;
    /// <summary>الموظف المحمَّل عليه (تحميل موظف فقط).</summary>
    public Guid? EmployeeId { get; set; }
    /// <summary>نوع حساب الموظف؛ الفراغ يعني جلسات موظفين.</summary>
    public string? EmployeeChargeType { get; set; }
    /// <summary>الحساب المدين المختار (تحميل على حساب فقط).</summary>
    public Guid? DebitAccountId { get; set; }
    public decimal Amount { get; set; }
    public DateTime DocDate { get; set; } = DateTime.Today;
    public string? Notes { get; set; }
}

/// <summary>
/// سقف التحميل المتاح على حجز: الأصغر من متبقي الحجز و(قيمة المنفذ − المسدد)،
/// لا يقل عن صفر. يُعرض في حوار التحميل ويُفرض خادميًا عند الإنشاء/التعديل.
/// </summary>
public sealed class BookingChargeableInfo
{
    public Guid BookingId { get; set; }
    /// <summary>قيمة المنفذ (بلا هدية/علاجي): Σ ROUND(GREATEST(delivered,invoiced) × السعر).</summary>
    public decimal ExecutedValue { get; set; }
    /// <summary>المسدد: العربون + كل سطور booking_payments (نقدية وتحميلات).</summary>
    public decimal PaidAmount { get; set; }
    /// <summary>متبقي الحجز: الإجمالي − العربون − السطور − المسوّى.</summary>
    public decimal RemainingDue { get; set; }
    public decimal CapAmount { get; set; }
}

/// <summary>سطر تحميل غير نقدي في تقرير الشفت (قسم مفصول، بلا أثر على عهدة الكاشير).</summary>
public sealed class ShiftNonCashChargeRow
{
    public Guid Id { get; set; }
    public string? DocNo { get; set; }
    public string? CustomerName { get; set; }
    public string? BookingNo { get; set; }
    /// <summary>خدمات الحجز (أو خدمة السطر المحدد إن رُبط التحميل بسطر).</summary>
    public string? ServiceName { get; set; }
    public string ChargeKind { get; set; } = BookingChargeKinds.Employee;
    public string? EmployeeName { get; set; }
    public string? EmployeeChargeType { get; set; }
    public string? DebitAccountName { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = BookingChargeStatuses.Draft;
}

/// <summary>قسم التحميلات غير النقدية في تقرير الشفت — خارج إجمالي التحصيلات والعدّ.</summary>
public sealed partial class ShiftReport
{
    public List<ShiftNonCashChargeRow> NonCashCharges { get; set; } = new();
    public decimal NonCashChargesTotal =>
        Math.Round(NonCashCharges.Sum(c => c.Amount), 2, MidpointRounding.AwayFromZero);
}
