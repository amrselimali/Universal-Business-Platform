using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>نتيجة تطبيق قواعد الوردية على فترة معروضة في شاشة الحضور.</summary>
public sealed record PayrollShiftPeriodApplyResult(
    int AppliedDays, int ApprovedSkippedDays, int WithoutShiftDays, int Employees);

public sealed partial class PayrollShiftService
{
    /// <summary>
    /// تطبيق قواعد الوردية على كل يوميات الفترة المعروضة دفعة واحدة، بنفس نطاق
    /// فلترة الشاشة (الفرع والموظفون المختارون والأيام) فلا يمسّ ما لا يراه
    /// المستخدم. اليومية المعتمدة تُتخطى كما في التطبيق الفردي — التراجع عن
    /// اعتماد الفترة أولاً ثم التطبيق ثم الاعتماد من جديد — ومن بلا وردية
    /// مسندة سارية يُعدّ في النتيجة بدل أن يبقى صفراً صامتاً.
    /// </summary>
    public async Task<PayrollShiftPeriodApplyResult> ApplyForPeriodAsync(
        DateOnly from, DateOnly to, Guid? branchId,
        IReadOnlyCollection<Guid>? employeeIds, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var rows = await _operations.ListAttendanceDaysAsync(from, to, branchId,
            employeeIds, ct);
        var employees = rows.Select(row => row.EmployeeId).Distinct().ToArray();
        var approvedSkipped = rows.Count(row => row.Status == "approved");
        var applied = 0;
        foreach (var employeeId in employees)
            applied += await ApplyCoreAsync(employeeId, from, to,
                onlyCycleEnabled: false, ct);
        var withoutShift = Math.Max(0, rows.Count - approvedSkipped - applied);
        if (applied > 0)
            await _audit.WriteAsync(actor, "attendance_daily", "attendance_period",
                "UPDATE", null, new
                {
                    from, to, branchId, applied, approvedSkipped, withoutShift,
                    employees = employees.Length
                }, ct);
        return new PayrollShiftPeriodApplyResult(applied, approvedSkipped,
            withoutShift, employees.Length);
    }
}
