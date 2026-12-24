using Ubp.Core.Models;

namespace Ubp.Core.Contracts;

/// <summary>
/// منافذ قراءة/كتابة تحتاجها الشاشات، معرَّفة في Core حتى لا تعتمد طبقة الواجهة على
/// Infrastructure (فصل العقد عن التخزين). تُنفَّذ في المستودعات القائمة نفسها بلا
/// تغيير سلوك: الواجهة العريضة تبقى في Infrastructure، وهذا النطاق الضيق هو ما
/// تستخدمه الصفحات فقط.
/// </summary>
public interface IPayrollAttendanceQueries
{
    Task<IReadOnlyList<PayrollAttendanceDaily>> ListAttendanceAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, CancellationToken ct = default);
    /// <summary>
    /// يوميات الحضور للعرض (0277): الموظف وفرعه ووقتا الدخول/الخروج والساعات المحسوبة
    /// وساعات يوم عمل الموظف — مفلترة بالفرع/الموظف/الأيام.
    /// </summary>
    /// <summary>فلترة الموظفين: مجموعة فارغة/غيابها = الكل، وموظف واحد = هو فقط.</summary>
    Task<IReadOnlyList<PayrollAttendanceDayRow>> ListAttendanceDaysAsync(DateOnly from, DateOnly to,
        Guid? branchId = null, IReadOnlyCollection<Guid>? employeeIds = null,
        CancellationToken ct = default);
    /// <summary>دورات المرتبات الأخيرة (فترة المرتب والمتغيرات) لاختيار فترة المتغيرات.</summary>
    Task<IReadOnlyList<PayrollRunWindow>> ListRunWindowsAsync(int limit = 24,
        CancellationToken ct = default);
    Task UpsertAttendanceAsync(PayrollAttendanceDaily attendance, CancellationToken ct = default);
    /// <summary>حالات البصمة الناقصة (طرف واحد) قبل الحساب مع وردية اليوم — 0286.</summary>
    Task<IReadOnlyList<PayrollIncompletePunchCase>> ListIncompletePunchCasesAsync(
        DateOnly from, DateOnly to, Guid? branchId = null, Guid? employeeId = null,
        CancellationToken ct = default);
    /// <summary>افتراضي فترة المرتب عند إنشاء دورة — 0286.</summary>
    Task<PayrollPeriodDefaults> GetPeriodDefaultsAsync(CancellationToken ct = default);
    Task SavePeriodDefaultsAsync(PayrollPeriodDefaults defaults, Guid? userId,
        CancellationToken ct = default);
    Task<int> ApproveAttendanceAsync(DateOnly from, DateOnly to,
        IReadOnlyCollection<Guid>? employeeIds, Guid userId,
        Guid? branchId = null, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollLeaveRequest>> ListLeavesAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateLeaveAsync(PayrollLeaveRequest leave, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollLeaveType>> ListLeaveTypesAsync(CancellationToken ct = default);
    Task UpsertLeaveTypeAsync(PayrollLeaveType type, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, Guid? includeCalculatedRunId = null, CancellationToken ct = default);
    Task<Guid> CreateAdjustmentAsync(PayrollAdjustment adjustment, Guid? actorUserId = null,
        string? actorName = null, CancellationToken ct = default);
    /// <summary>اعتماد تسوية مسودة فتدخل حساب الدورة (المسودة لا تُحسب).</summary>
    Task<bool> ApproveAdjustmentAsync(Guid id, Guid? actorUserId = null, string? actorName = null,
        CancellationToken ct = default);
}

/// <summary>قوائم اختيار الموظفين لشاشات المرتبات (قراءة فقط).</summary>
public interface IEmployeeOptionsQuery
{
    Task<IReadOnlyList<Employee>> ListOptionsAsync(CancellationToken ct = default,
        bool includeSeniorManagement = false);
    Task<IReadOnlyList<Employee>> ListOptionsAsync(IReadOnlyCollection<Guid> branchIds,
        bool allBranches, CancellationToken ct = default, bool includeSeniorManagement = false);
    Task<IReadOnlyList<Employee>> ListActiveOptionsAsync(IReadOnlyCollection<Guid> branchIds,
        bool allBranches, CancellationToken ct = default, bool timeManagedOnly = false,
        bool includeSeniorManagement = false);
}

/// <summary>عدد أعضاء كل مجموعة مرتبات (شاشة المجموعات).</summary>
public interface IPayrollGroupsQuery
{
    Task<IReadOnlyDictionary<Guid, int>> ListGroupMemberCountsAsync(CancellationToken ct = default);
}

/// <summary>الدورات التي لها قيود دفع مسودة معلّقة (شاشة الدورات — قراءة فقط).</summary>
public interface IPayrollDraftPaymentsQuery
{
    Task<IReadOnlyCollection<Guid>> ListRunsWithPendingDraftPaymentsAsync(
        IEnumerable<Guid> runIds, CancellationToken ct = default);
}
