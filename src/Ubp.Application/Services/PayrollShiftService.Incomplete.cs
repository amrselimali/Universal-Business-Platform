using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// جزء من PayrollShiftService — المرحلة 1 (0286): قائمة حالات البصمة الناقصة
/// قبل الحساب واعتماد استكمالها من الشاشة، والحضور المعياري للفروع.
/// الاستكمال لا يحدث تلقائياً أبداً: اقتراح بساعات الموظف القياسية واتجاه
/// مقترح من وقت البصمة ونمط الموظف، والاعتماد أو التعديل من الشاشة. من لا
/// ساعات قياسية له (بلا وردية) لا اقتراح له ويلزمه وقت فعلي يدخله المستخدم.
/// </summary>
public sealed partial class PayrollShiftService
{
    /// <summary>حالات البصمة الناقصة في الفترة مع اقتراح الاستكمال لكل حالة مفعّلة.</summary>
    public async Task<IReadOnlyList<PayrollIncompletePunchCase>> ListIncompleteCasesAsync(
        DateOnly from, DateOnly to, Guid? branchId = null, Guid? employeeId = null,
        CancellationToken ct = default)
    {
        var cases = await _operations.ListIncompletePunchCasesAsync(from, to, branchId, employeeId, ct);
        if (cases.Count == 0) return cases;
        // نمط كل موظف: وسيط دخوله/خروجه من أيام الفترة الكاملة (طرفان معاً).
        var attendance = await _operations.ListAttendanceAsync(from, to, employeeId, ct);
        var patterns = attendance
            .Where(day => day.CheckIn is not null && day.CheckOut is not null)
            .GroupBy(day => day.EmployeeId)
            .ToDictionary(group => group.Key, group => (
                In: PayrollIncompletePunch.Median(group.Select(day => day.CheckIn!.Value).ToList()),
                Out: PayrollIncompletePunch.Median(group.Select(day => day.CheckOut!.Value).ToList())));
        foreach (var punchCase in cases)
        {
            if (!punchCase.CompletionEnabled || punchCase.StandardHours <= 0) continue;
            var punch = punchCase.CheckIn ?? punchCase.CheckOut;
            if (punch is not { } punchTime) continue;
            patterns.TryGetValue(punchCase.EmployeeId, out var pattern);
            var patternIn = pattern.In ?? ParseTime(punchCase.ShiftStartTime);
            var patternOut = pattern.Out ?? ParseTime(punchCase.ShiftEndTime);
            var suggestion = PayrollIncompletePunch.Suggest(punchTime,
                (int)decimal.Round(punchCase.StandardHours * 60), punchCase.ShiftBreakMinutes,
                ParseTime(punchCase.IncompleteThresholdTime), patternIn, patternOut);
            if (suggestion is null) continue;
            punchCase.SuggestedCheckIn = suggestion.SuggestedCheckIn;
            punchCase.SuggestedCheckOut = suggestion.SuggestedCheckOut;
            punchCase.SuggestedDirection = suggestion.SuggestedDirection;
            punchCase.SuggestionReason = suggestion.ReasonCode;
        }
        return cases;
    }

    /// <summary>
    /// اعتماد استكمال حالة من الشاشة بالوقتين المعروضين/المعدَّلين: تُحسب ساعات
    /// العمل منهما وتُحفظ اليومية معالجة مع الحفاظ على إضافي/غياب/عطلة قائمة.
    /// الوقتان إلزاميان — بلا وقت فعلي لا اعتماد (خصوصاً من لا ساعات قياسية له).
    /// </summary>
    public async Task ApproveCompletionAsync(Guid employeeId, DateOnly workDate,
        TimeOnly checkIn, TimeOnly checkOut, ActorContext actor, CancellationToken ct = default)
    {
        await EnsureAsync(actor, ActionCodes.Edit, ct);
        var existing = (await _operations.ListAttendanceAsync(workDate, workDate, employeeId, ct))
            .SingleOrDefault()
            ?? throw new InvalidOperationException("يومية الحضور غير موجودة — حدّث القائمة ثم أعد المحاولة.");
        var worked = PayrollAttendanceHours.FromTimes(checkIn, checkOut)
            ?? throw new InvalidOperationException("وقت الدخول ووقت الخروج مطلوبان لاعتماد الاستكمال.");
        await _operations.UpsertAttendanceAsync(new PayrollAttendanceDaily
        {
            Id = existing.Id, EmployeeId = employeeId, WorkDate = workDate,
            WorkedHours = worked, OvertimeHours = existing.OvertimeHours,
            AbsenceHours = existing.AbsenceHours, LateHours = existing.LateHours,
            WeekendOvertimeHours = existing.WeekendOvertimeHours,
            WeekendOvertimeMultiplier = existing.WeekendOvertimeMultiplier,
            CheckIn = checkIn, CheckOut = checkOut, Status = "processed"
        }, ct);
        await _audit.WriteAsync(actor, "attendance_daily", employeeId.ToString(), "UPDATE", null,
            new { workDate, checkIn = checkIn.ToString("HH:mm"), checkOut = checkOut.ToString("HH:mm"),
                worked, completion = true }, ct);
    }

    /// <summary>الحضور المعياري لكل فرع للعرض في شاشة إعدادات الحضور (0286).</summary>
    public Task<IReadOnlyList<BranchAttendanceStandard>> ListBranchStandardsAsync(
        CancellationToken ct = default) => _shifts.ListBranchStandardsAsync(ct);

    /// <summary>حفظ الحضور المعياري لفرع — صلاحية تعديل شاشة إعدادات الحضور.</summary>
    public async Task SaveBranchStandardAsync(Guid branchId, string? standardArrivalTime,
        ActorContext actor, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollAttendanceDevices,
                ActionCodes.Edit, ct))
            throw new ForbiddenException();
        await _shifts.UpsertBranchStandardAsync(branchId, standardArrivalTime, actor.UserId, ct);
        await _audit.WriteAsync(actor, "branch_attendance_standards", branchId.ToString(),
            "UPDATE", null, new { standardArrivalTime }, ct);
    }

    private static TimeOnly? ParseTime(string? value) =>
        TimeOnly.TryParse(value, out var time) ? time : null;
}
