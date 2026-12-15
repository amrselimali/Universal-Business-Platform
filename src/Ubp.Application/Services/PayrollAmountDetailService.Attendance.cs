using System.Globalization;
using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// جزء الحضور من تفصيل الرقم: غياب/تأخير/إضافي بمكوناته الفعلية كلها
/// سطراً سطراً كما حسبها المحرك تماماً — أيام اليومية، والأيام بلا صف
/// حضور، وأيام الإجازة غير المدفوعة، وأيام الراحة المستثناة، والسقف
/// والتسويات اليدوية — بسعر ساعة حقيقي من أساس الحساب (راتب الأساس
/// المنسَّب ÷ مقسوم الأيام ÷ ساعات يوم العمل، أو السعر الصريح في ملف
/// الموظف) لا مستنتجاً بقسمة الرقم على ساعات اليومية، فلا يُحمَّل
/// مكوّن بلا أسطر على يوم واحد ولا يظهر سعر وهمي.
/// </summary>
public sealed partial class PayrollAmountDetailService
{
    private sealed record AttendanceBasis(
        PayrollAttendanceSettings Settings, decimal HourlyRate, decimal BasisSalary,
        decimal DivisorDays, decimal ProratedGross, bool ExplicitRate,
        IReadOnlyList<PayrollItem> Items, IReadOnlyList<PayrollItemPolicy> Policies,
        DateOnly? HireDate, DateOnly? ServiceEndDate, bool TimeManaged, bool LatenessEnabled);

    private async Task<IReadOnlyList<PayrollAmountDetailLine>> AttendanceLinesAsync(
        System.Data.Common.DbConnection connection, Context context, bool overtime,
        CancellationToken ct, bool lateness = false)
    {
        var basis = await LoadAttendanceBasisAsync(connection, context, ct);
        var settings = basis.Settings;
        var lines = new List<PayrollAmountDetailLine>
        {
            new()
            {
                IsInfo = true,
                TitleAr = $"سعر الساعة {Rate(basis.HourlyRate)}",
                TitleEn = $"Hourly rate {Rate(basis.HourlyRate)}",
                InfoAr = basis.ExplicitRate
                    ? "سعر ساعة صريح مضبوط في ملف الموظف"
                    : $"أساس {N(basis.BasisSalary)} ÷ {basis.DivisorDays} يوم ÷ {N(settings.HoursPerDay)} ساعة يوم عمل",
                InfoEn = basis.ExplicitRate
                    ? "Explicit hourly rate set in the employee file"
                    : $"Basis {N(basis.BasisSalary)} ÷ {basis.DivisorDays} days ÷ {N(settings.HoursPerDay)} work hours/day",
                Amount = basis.HourlyRate
            }
        };
        var adjustments = await AdjustmentLinesAsync(connection, context, ct);
        if (overtime && adjustments.Count > 0 && adjustments.Sum(l => l.Amount) != 0m)
        {
            lines.Add(Info(
                "قيمة يدوية مدخلة لبند الإضافي غلبت المحسوب من الحضور في الحساب، فالمكونات هي التسويات التالية فقط.",
                "A manual overtime value overrode the attendance-computed amount; components are the adjustments below only."));
            lines.AddRange(adjustments);
            return lines;
        }

        var attendance = (await connection.QueryAsync<PayrollAttendanceDaily>(
            new CommandDefinition("""
                SELECT id AS Id, employee_id AS EmployeeId, work_date AS WorkDate,
                    worked_hours AS WorkedHours, overtime_hours AS OvertimeHours,
                    absence_hours AS AbsenceHours, late_hours AS LateHours,
                    weekend_overtime_hours AS WeekendOvertimeHours,
                    weekend_overtime_multiplier AS WeekendOvertimeMultiplier,
                    check_in AS CheckIn, check_out AS CheckOut, status AS Status
                FROM attendance_daily
                WHERE employee_id = @EmployeeId
                  AND work_date BETWEEN @VariablesFrom AND @VariablesTo
                ORDER BY work_date
                """, context, cancellationToken: ct))).ToList();
        var leaves = (await connection.QueryAsync<PayrollLeaveRequest>(
            new CommandDefinition("""
                SELECT lr.id AS Id, lr.employee_id AS EmployeeId,
                    lr.leave_type_code AS LeaveTypeCode, lr.from_date AS FromDate,
                    lr.to_date AS ToDate, lr.days AS Days, lr.status AS Status,
                    COALESCE(lt.is_paid, true) AS IsPaid
                FROM leave_requests lr
                LEFT JOIN leave_types lt ON lower(lt.code) = lower(lr.leave_type_code)
                    AND lt.is_active
                WHERE lr.employee_id = @EmployeeId
                  AND lr.to_date >= @VariablesFrom AND lr.from_date <= @VariablesTo
                ORDER BY lr.from_date
                """, context, cancellationToken: ct))).ToList();
        var (approvedDates, paidDates, unpaidDates) =
            PayrollAttendancePhase1Rules.LeaveDateSets(
                leaves, context.VariablesFrom, context.VariablesTo);
        attendance = PayrollAttendancePhase1Rules.ClearPaidLeaveAbsence(
            attendance, paidDates, settings.PaidLeaveClearsAbsence).ToList();

        var scheduled = await LoadScheduledBasisAsync(connection, context, overtime, ct);
        if (overtime) AddOvertimeLines(lines, attendance, basis, scheduled);
        else if (lateness) AddLatenessLines(lines, attendance, basis, scheduled);
        else AddAbsenceLines(lines, attendance, leaves, approvedDates, unpaidDates,
            basis, context, scheduled);
        lines.AddRange(adjustments);
        return lines;
    }

    private void AddOvertimeLines(List<PayrollAmountDetailLine> lines,
        IReadOnlyList<PayrollAttendanceDaily> attendance, AttendanceBasis basis,
        IReadOnlyDictionary<DateOnly, (string Ar, string En)> scheduled)
    {
        var settings = basis.Settings;
        var consumed = 0m;
        foreach (var day in attendance.Where(d =>
                     d.OvertimeHours > 0 || d.WeekendOvertimeHours > 0))
        {
            var weight = day.OvertimeHours * Math.Max(0, settings.OvertimeMultiplier);
            var note = "";
            var noteEn = "";
            if (settings.OvertimeTier2ThresholdHours is { } threshold
                && settings.OvertimeTier2Multiplier is { } tier2)
            {
                var first = Math.Min(day.OvertimeHours,
                    Math.Max(0, threshold - consumed));
                var second = day.OvertimeHours - first;
                weight = first * Math.Max(0, settings.OvertimeMultiplier)
                         + second * Math.Max(0, tier2);
                if (second > 0)
                {
                    note = $" (شريحة أولى {N(first)} س × {N(settings.OvertimeMultiplier)}"
                           + $" + شريحة ثانية {N(second)} س × {N(tier2)})";
                    noteEn = $" (tier 1 {N(first)} h × {N(settings.OvertimeMultiplier)}"
                             + $" + tier 2 {N(second)} h × {N(tier2)})";
                }
            }
            consumed += day.OvertimeHours;
            var weekendWeight = day.WeekendOvertimeHours
                                * Math.Max(0, day.WeekendOvertimeMultiplier);
            weight += weekendWeight;
            lines.Add(new PayrollAmountDetailLine
            {
                Date = day.WorkDate, TitleAr = "إضافي اليوم", TitleEn = "Day overtime",
                InfoAr = $"دخول {Time(day.CheckIn)} · خروج {Time(day.CheckOut)} · "
                         + $"مدة الإضافي {N(day.OvertimeHours + day.WeekendOvertimeHours)} س{note}"
                         + (day.WeekendOvertimeHours > 0
                             ? $" + عطلة {N(day.WeekendOvertimeHours)} س × {N(day.WeekendOvertimeMultiplier)}"
                             : "")
                         + $" · ساعات موزونة {N(weight)} × سعر الساعة {Rate(basis.HourlyRate)}"
                         + ScheduledText(scheduled, day.WorkDate).Ar,
                InfoEn = $"In {Time(day.CheckIn)} · Out {Time(day.CheckOut)} · "
                         + $"Overtime {N(day.OvertimeHours + day.WeekendOvertimeHours)} h{noteEn}"
                         + (day.WeekendOvertimeHours > 0
                             ? $" + weekend {N(day.WeekendOvertimeHours)} h × {N(day.WeekendOvertimeMultiplier)}"
                             : "")
                         + $" · Weighted hours {N(weight)} × hourly rate {Rate(basis.HourlyRate)}"
                         + ScheduledText(scheduled, day.WorkDate).En,
                Amount = Round2(weight * basis.HourlyRate)
            });
        }
        if (lines.Count == 1)
            lines.Add(Info("لا أيام إضافي في يومية الحضور لفترة متغيرات الدورة.",
                "No overtime days in the attendance daily for the variables period."));
    }

    private void AddAbsenceLines(List<PayrollAmountDetailLine> lines,
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        IReadOnlyList<PayrollLeaveRequest> leaves,
        HashSet<DateOnly> approvedDates, HashSet<DateOnly> unpaidDates,
        AttendanceBasis basis, Context context,
        IReadOnlyDictionary<DateOnly, (string Ar, string En)> scheduled)
    {
        var settings = basis.Settings;
        var enabled = settings.AbsenceDeductionEnabled;
        if (!enabled)
            lines.Add(Info(
                "خصم الغياب معطّل في قاعدة الحضور، فمكونات الغياب التالية معلوماتية بقيمة صفر في الحساب.",
                "Absence deduction is disabled in the attendance rule; components below are informational at zero in the calculation."));
        decimal Value(decimal hours) => enabled ? Round2(hours * basis.HourlyRate) : 0m;

        foreach (var day in attendance.Where(d => d.AbsenceHours > 0))
            lines.Add(new PayrollAmountDetailLine
            {
                Date = day.WorkDate, IsInfo = !enabled,
                TitleAr = "غياب اليوم", TitleEn = "Day absence",
                InfoAr = $"دخول {Time(day.CheckIn)} · خروج {Time(day.CheckOut)} · "
                         + $"حضور {N(day.WorkedHours)} س · مدة الغياب {N(day.AbsenceHours)} س"
                         + $" × سعر الساعة {Rate(basis.HourlyRate)}"
                         + ScheduledText(scheduled, day.WorkDate).Ar,
                InfoEn = $"In {Time(day.CheckIn)} · Out {Time(day.CheckOut)} · "
                         + $"Worked {N(day.WorkedHours)} h · Absence {N(day.AbsenceHours)} h"
                         + $" × hourly rate {Rate(basis.HourlyRate)}"
                         + ScheduledText(scheduled, day.WorkDate).En,
                Amount = Value(day.AbsenceHours)
            });

        // نشط بلا حضور: الحساب يصفّر الأيام المفقودة وغير المدفوعة معاً.
        var noAttendance = PayrollNoAttendanceAlertModes.Normalize(
                settings.NoAttendanceAlertMode) != PayrollNoAttendanceAlertModes.Off
            && PayrollAttendancePhase1Rules.HasNoAttendance(
                attendance, approvedDates.Count > 0);
        if (noAttendance)
        {
            lines.Add(Info(
                "لا حضور طوال الفترة وإعداد التنبيه مفعّل، فلم يُطبَّق خصم الأيام بلا صف ولا الإجازة غير المدفوعة في الحساب.",
                "No attendance all period with the alert setting on; missing-day and unpaid-leave deductions were not applied."));
            return;
        }

        var rule = PayrollManualItems.ResolveMissingAbsenceRule(
            basis.Items, basis.Policies, context.SalaryTo);
        var missing = MissingDates(context, basis, attendance, approvedDates,
            unpaidDates, rule);
        var rest = Math.Min(Math.Max(0, settings.RestDayAllowance), missing.Count);
        for (var i = 0; i < missing.Count; i++)
        {
            var isRest = i < rest;
            lines.Add(new PayrollAmountDetailLine
            {
                Date = missing[i], IsInfo = isRest || !enabled,
                TitleAr = isRest ? "يوم راحة مستثنى" : "يوم بلا صف حضور",
                TitleEn = isRest ? "Excluded rest day" : "Day with no attendance row",
                InfoAr = isRest
                    ? "ضمن عدّاد أيام الراحة المضبوط في سياسة الوردية فلا يُحسب غياباً"
                    : $"لا صف يومية ولا إجازة معتمدة · {N(settings.HoursPerDay)} س"
                      + $" × سعر الساعة {Rate(basis.HourlyRate)}",
                InfoEn = isRest
                    ? "Within the rest-day allowance in the shift policy; not counted as absence"
                    : $"No daily row and no approved leave · {N(settings.HoursPerDay)} h"
                      + $" × hourly rate {Rate(basis.HourlyRate)}",
                Amount = isRest ? 0m : Value(settings.HoursPerDay)
            });
        }

        foreach (var (date, leave) in UnpaidLeaveDates(context, leaves, attendance))
            lines.Add(new PayrollAmountDetailLine
            {
                Date = date, IsInfo = !enabled,
                TitleAr = "إجازة غير مدفوعة", TitleEn = "Unpaid leave",
                InfoAr = $"نوع {leave.LeaveTypeCode} · {N(settings.HoursPerDay)} س"
                         + $" × سعر الساعة {Rate(basis.HourlyRate)}",
                InfoEn = $"Type {leave.LeaveTypeCode} · {N(settings.HoursPerDay)} h"
                         + $" × hourly rate {Rate(basis.HourlyRate)}",
                Amount = Value(settings.HoursPerDay)
            });

        // سقف الخصم بالراتب الإجمالي المنسَّب كما في المحرك.
        var raw = lines.Where(l => !l.IsInfo).Sum(l => l.Amount);
        var cap = Math.Max(0, basis.ProratedGross);
        if (enabled && raw > cap)
            lines.Add(new PayrollAmountDetailLine
            {
                TitleAr = "سقف خصم الغياب", TitleEn = "Absence deduction cap",
                InfoAr = $"الخصم مقفول بالراتب الإجمالي المنسَّب {N(cap)}",
                InfoEn = $"Deduction capped at prorated gross {N(cap)}",
                Amount = cap - raw
            });
    }

    private static (string Ar, string En) ScheduledText(
        IReadOnlyDictionary<DateOnly, (string Ar, string En)> scheduled, DateOnly day) =>
        scheduled.TryGetValue(day, out var text) ? text : ("", "");

    private static decimal Round2(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string Rate(decimal value) =>
        value.ToString("0.0000", CultureInfo.InvariantCulture);
}
