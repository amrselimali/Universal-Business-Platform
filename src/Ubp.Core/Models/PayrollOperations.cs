namespace Ubp.Core.Models;

public sealed class PayrollAttendanceDaily
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public DateOnly WorkDate { get; set; }
    public decimal WorkedHours { get; set; }
    public decimal OvertimeHours { get; set; }
    public decimal AbsenceHours { get; set; }
    /// <summary>
    /// ساعات التأخير المفصولة عن الغياب (0295): الجزء المتأخر من اليوم كما حسبته
    /// قواعد الوردية، وساعات الغياب صافية بلا هذا الجزء — والمجموع هو نفسه الرقم
    /// المدمج القديم فلا يتغير أي مبلغ.
    /// </summary>
    public decimal LateHours { get; set; }
    /// <summary>ساعات حضور يوم العطلة المحتسبة إضافياً — لقطة من قواعد الوردية (0275).</summary>
    public decimal WeekendOvertimeHours { get; set; }
    /// <summary>معامل ساعات العطلة المطبَّق وقت التطبيق (2/معامل الإضافي/1) — 0275.</summary>
    public decimal WeekendOvertimeMultiplier { get; set; } = 1m;
    /// <summary>وقت الدخول في التسجيل اليدوي (0277) — NULL للصفوف المستوردة/القديمة.</summary>
    public TimeOnly? CheckIn { get; set; }
    /// <summary>وقت الخروج في التسجيل اليدوي (0277).</summary>
    public TimeOnly? CheckOut { get; set; }
    public string Status { get; set; } = "raw";
    public int Version { get; set; }
}

/// <summary>حساب ساعات العمل من وقتَي الدخول والخروج (0277) — يدعم الوردية الليلية.</summary>
public static class PayrollAttendanceHours
{
    /// <summary>
    /// ساعات العمل بين الوقتين؛ إن كان الخروج لا يلي الدخول (نفس الدقيقة أو قبلها)
    /// فهو دوام ليلي فيُضاف 24 ساعة. يرجع null إن غاب أحد الوقتين.
    /// </summary>
    public static decimal? FromTimes(TimeOnly? checkIn, TimeOnly? checkOut)
    {
        if (checkIn is not { } start || checkOut is not { } end) return null;
        var minutes = end.Hour * 60 + end.Minute - (start.Hour * 60 + start.Minute);
        if (minutes <= 0) minutes += 24 * 60;
        return decimal.Round(minutes / 60m, 2);
    }
}

/// <summary>
/// سطر يومية حضور للعرض في شاشة الحضور (0277): الموظف وفرعه + وقتا الدخول والخروج
/// + الساعات المحسوبة + ساعات يوم عمل الموظف (من سياسة ورديته) لحساب أيام الغياب.
/// </summary>
public sealed class PayrollAttendanceDayRow
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    public DateOnly WorkDate { get; set; }
    public TimeOnly? CheckIn { get; set; }
    public TimeOnly? CheckOut { get; set; }
    public decimal WorkedHours { get; set; }
    public decimal OvertimeHours { get; set; }
    public decimal AbsenceHours { get; set; }
    /// <summary>ساعات التأخير المفصولة (0295) — الجزء المتأخر من اليوم.</summary>
    public decimal LateHours { get; set; }
    public decimal WeekendOvertimeHours { get; set; }
    /// <summary>معامل ساعات العطلة المسجَّل على الصف (لحفظه عند التعديل اليدوي).</summary>
    public decimal WeekendOvertimeMultiplier { get; set; } = 1m;
    public decimal HoursPerDay { get; set; } = 8m;
    public string Status { get; set; } = "raw";

    /// <summary>ساعات الإضافي المعروضة = إضافي اليوم + ساعات العطلة المحتسبة إضافياً.</summary>
    public decimal TotalOvertimeHours => OvertimeHours + WeekendOvertimeHours;

    /// <summary>ساعات التأخير المعروضة = العمود المفصول (0295).</summary>
    public decimal TotalLateHours => LateHours;

    /// <summary>أيام الغياب = ساعات الغياب الصافية ÷ ساعات يوم عمل الموظف (سياسة ورديته).</summary>
    public decimal AbsenceDays => HoursPerDay <= 0
        ? 0m
        : decimal.Round(AbsenceHours / HoursPerDay, 2, MidpointRounding.AwayFromZero);
}

/// <summary>دورة مرتبات لاختيار فترة المتغيرات في شاشة الحضور (0277).</summary>
public sealed class PayrollRunWindow
{
    public Guid Id { get; set; }
    public string Status { get; set; } = "";
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    public string? GroupName { get; set; }
    public DateOnly SalaryFrom { get; set; }
    public DateOnly SalaryTo { get; set; }
    public DateOnly VariablesFrom { get; set; }
    public DateOnly VariablesTo { get; set; }

    /// <summary>وصف مختصر للقائمة: الفرع — فترة المرتب — فترة المتغيرات.</summary>
    public string Display =>
        $"{(string.IsNullOrWhiteSpace(BranchName) ? "كل الفروع" : BranchName)} · " +
        $"مرتب {SalaryFrom:yyyy-MM-dd} → {SalaryTo:yyyy-MM-dd} · " +
        $"متغيرات {VariablesFrom:yyyy-MM-dd} → {VariablesTo:yyyy-MM-dd}" +
        $"{(string.IsNullOrWhiteSpace(GroupName) ? "" : $" · {GroupName}")}";
}

public sealed class PayrollLeaveRequest
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string LeaveTypeCode { get; set; } = "";
    public DateOnly FromDate { get; set; }
    public DateOnly ToDate { get; set; }
    public decimal Days { get; set; }
    public string Status { get; set; } = "draft";
    /// <summary>من نوع الإجازة (0284) — نوع غير معرّف يبقى مدفوعاً افتراضياً.</summary>
    public bool IsPaid { get; set; } = true;
}

/// <summary>نوع إجازة بعلامة مدفوع/غير مدفوع (0284).</summary>
public sealed class PayrollLeaveType
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsPaid { get; set; } = true;
    public bool IsActive { get; set; } = true;
}

/// <summary>حالات تسوية المرتب اليدوية — المعتمدة فقط تدخل حساب الدورة/المحاكاة
/// (المرحلة 1: المسودة كانت تُحسب كالمعتمدة).</summary>
public static class PayrollAdjustmentStatuses
{
    public const string Draft = "draft";
    public const string Approved = "approved";
    /// <summary>حُسبت في دورة (0303): تحمل رقم الدورة فلا تدخل دورة أخرى.</summary>
    public const string Calculated = "calculated";
    /// <summary>أُلغيت بعد الاعتماد وقبل الحساب (0303).</summary>
    public const string Cancelled = "cancelled";

    public static bool IsDraft(string? status) =>
        string.Equals(status, Draft, StringComparison.OrdinalIgnoreCase);

    public static bool IsApproved(string? status) =>
        string.Equals(status, Approved, StringComparison.OrdinalIgnoreCase);

    public static bool IsCalculated(string? status) =>
        string.Equals(status, Calculated, StringComparison.OrdinalIgnoreCase);

    public static bool IsCancelled(string? status) =>
        string.Equals(status, Cancelled, StringComparison.OrdinalIgnoreCase);

    /// <summary>كل الحالات (لفلاتر السجل) — 0303.</summary>
    public static readonly string[] All = { Draft, Approved, Calculated, Cancelled };

    /// <summary>صالحة للحساب: المعتمدة، وكذلك المحسوبة في الدورة نفسها (إعادة حساب دورة).</summary>
    public static bool IsUsable(string? status) => IsApproved(status) || IsCalculated(status);
}

public sealed class PayrollAdjustment
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid? PayrollItemId { get; set; }
    public decimal Amount { get; set; }
    public DateOnly EffectiveDate { get; set; }
    public bool IsTaxable { get; set; }
    public bool IsInsurable { get; set; }
    public string Status { get; set; } = "draft";
    /// <summary>سبب التسوية — إلزامي عند الحفظ (0303).</summary>
    public string Reason { get; set; } = "";
    public Guid? CreatedBy { get; set; }
    public DateTime? CreatedAt { get; set; }
    /// <summary>الدورة التي حسبت التسوية — تُملأ عند الحساب فلا تتكرر (0303).</summary>
    public Guid? CalculatedInRunId { get; set; }
    public DateTime? CalculatedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public Guid? CancelledBy { get; set; }
    // حقول عرض من الجداول المرتبطة (قراءة فقط)
    public string? EmployeeCode { get; set; }
    public string? EmployeeNameAr { get; set; }
    /// <summary>فرع الموظف للعرض — يمنع لبس الأكواد المكررة بين الفروع.</summary>
    public string? EmployeeBranchName { get; set; }
    /// <summary>فترة راتب الدورة التي حسبت التسوية (بدل عرض رقمها الخام).</summary>
    public DateOnly? RunSalaryFrom { get; set; }
    public DateOnly? RunSalaryTo { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemNameAr { get; set; }
}

public sealed class EmployeeLoan
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public decimal Principal { get; set; }
    public decimal OutstandingBalance { get; set; }
    public int Installments { get; set; }
    public string Status { get; set; } = "draft";
}
