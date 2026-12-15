using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// قواعد المرحلة 1 (الحضور — 0286) المشتركة بين دورة المرتبات والمحاكاة حتى
/// لا يختلفا: مسح غياب يومية الإجازة المدفوعة المعتمدة، وكشف النشط بلا حضور
/// طوال الفترة، وعدّ حالات البصمة الناقصة قبل الحساب. كلها معطّلة افتراضياً
/// من سياسة الوردية — بلا تفعيل يبقى السلوك القائم كما هو.
/// </summary>
public static class PayrollAttendancePhase1Rules
{
    /// <summary>
    /// إجازة مدفوعة معتمدة تمسح ساعات غياب صف اليومية في يومها (نسخة في الذاكرة
    /// للحساب فقط — لا تُكتب فوق اليومية). بلا تفعيل ترجع القائمة كما هي.
    /// </summary>
    public static IReadOnlyList<PayrollAttendanceDaily> ClearPaidLeaveAbsence(
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        IReadOnlyCollection<DateOnly> paidLeaveDates, bool enabled)
    {
        if (!enabled || paidLeaveDates.Count == 0) return attendance;
        return attendance.Select(day => day.AbsenceHours > 0 && paidLeaveDates.Contains(day.WorkDate)
            ? new PayrollAttendanceDaily
            {
                Id = day.Id, EmployeeId = day.EmployeeId, WorkDate = day.WorkDate,
                WorkedHours = day.WorkedHours, OvertimeHours = day.OvertimeHours,
                AbsenceHours = 0m, WeekendOvertimeHours = day.WeekendOvertimeHours,
                WeekendOvertimeMultiplier = day.WeekendOvertimeMultiplier,
                CheckIn = day.CheckIn, CheckOut = day.CheckOut, Status = day.Status,
                Version = day.Version
            }
            : day).ToList();
    }

    /// <summary>
    /// نشط بلا حضور طوال الفترة: لا يومية بساعات عمل ولا وقت دخول/خروج،
    /// وبلا إجازة معتمدة تغطي الفترة (الإجازة ليست غياباً عن الحضور).
    /// </summary>
    public static bool HasNoAttendance(IReadOnlyList<PayrollAttendanceDaily> attendance,
        bool hasApprovedLeave) =>
        !hasApprovedLeave && !attendance.Any(day =>
            day.WorkedHours > 0 || day.CheckIn is not null || day.CheckOut is not null);

    /// <summary>
    /// عدد أيام البصمة الناقصة في الفترة (0305): طرف واحد فقط، أو يوم
    /// بلا أي بصمة ولا ساعات مسجلة أصلاً — يوم الغياب المسجل بساعات
    /// غياب ليس ناقصاً.
    /// </summary>
    public static int IncompletePunchDays(IReadOnlyList<PayrollAttendanceDaily> attendance) =>
        attendance.Count(day => (day.CheckIn is null) != (day.CheckOut is null)
            || (day.CheckIn is null && day.CheckOut is null
                && day.WorkedHours == 0 && day.AbsenceHours == 0
                && day.OvertimeHours == 0 && day.LateHours == 0));

    /// <summary>تواريخ إجازة معتمدة مدفوعة/غير مدفوعة من قائمة الإجازات (مقصوصة بالنافذة).</summary>
    public static (HashSet<DateOnly> Approved, HashSet<DateOnly> Paid, HashSet<DateOnly> Unpaid)
        LeaveDateSets(IReadOnlyList<PayrollLeaveRequest> leaves, DateOnly from, DateOnly to)
    {
        var approved = new HashSet<DateOnly>();
        var paid = new HashSet<DateOnly>();
        var unpaid = new HashSet<DateOnly>();
        foreach (var leave in leaves.Where(l =>
                     string.Equals(l.Status, "approved", StringComparison.OrdinalIgnoreCase)))
        {
            var start = leave.FromDate > from ? leave.FromDate : from;
            var end = leave.ToDate < to ? leave.ToDate : to;
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                approved.Add(day);
                (leave.IsPaid ? paid : unpaid).Add(day);
            }
        }
        return (approved, paid, unpaid);
    }
}
