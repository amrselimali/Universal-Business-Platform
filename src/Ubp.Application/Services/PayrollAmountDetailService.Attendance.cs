using System.Globalization;
using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء الحضور من تفصيل الرقم: إضافي/غياب بسطر لكل يوم.</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>
    /// إضافي/غياب بسطر لكل يوم حضور في فترة المتغيرات: التاريخ ووقتا
    /// الدخول والخروج ومدة الإضافي/الغياب وسعر الساعة الفعلي وقيمة اليوم،
    /// بساعات موزونة بمعامل الإضافي وشريحته الثانية ومعامل العطلة المسجَّل
    /// كما سعرها الحساب. قيمة يدوية لبند الإضافي (تسوية معتمدة) تغلب
    /// المحسوب في الحساب، فتُعرض بسطورها وتواريخها بدل أيام الحضور.
    /// </summary>
    private async Task<IReadOnlyList<PayrollAmountDetailLine>> AttendanceLinesAsync(
        System.Data.Common.DbConnection connection, Context context, bool overtime,
        CancellationToken ct)
    {
        if (overtime)
        {
            var manual = await AdjustmentLinesAsync(connection, context, ct);
            if (manual.Count > 0 && manual.Sum(l => l.Amount) != 0m)
            {
                manual.Add(Info(
                    "قيمة يدوية مدخلة لبند الإضافي غلبت المحسوب من الحضور في الحساب.",
                    "A manual overtime value overrode the attendance-computed amount."));
                return manual;
            }
        }
        var days = (await connection.QueryAsync<PayrollAttendanceDaily>(
            new CommandDefinition("""
                SELECT id AS Id, employee_id AS EmployeeId, work_date AS WorkDate,
                    worked_hours AS WorkedHours, overtime_hours AS OvertimeHours,
                    absence_hours AS AbsenceHours,
                    weekend_overtime_hours AS WeekendOvertimeHours,
                    weekend_overtime_multiplier AS WeekendOvertimeMultiplier,
                    check_in AS CheckIn, check_out AS CheckOut, status AS Status
                FROM attendance_daily
                WHERE employee_id = @EmployeeId
                  AND work_date BETWEEN @VariablesFrom AND @VariablesTo
                  AND (@overtime AND (overtime_hours > 0 OR weekend_overtime_hours > 0)
                       OR NOT @overtime AND absence_hours > 0)
                ORDER BY work_date
                """, new
            {
                context.EmployeeId, context.VariablesFrom, context.VariablesTo, overtime
            }, cancellationToken: ct))).ToList();
        if (days.Count == 0)
            return new[]
            {
                Info(overtime
                        ? "لا أيام إضافي في يومية الحضور لفترة متغيرات الدورة — الرقم من مصدر آخر (قيمة يدوية/معادلة) ومرجعه: "
                          + (context.FormulaReference ?? "—")
                        : "لا أيام غياب/تأخير في يومية الحضور لفترة متغيرات الدورة — قد يكون الخصم من أيام بلا صف أو إجازة غير مدفوعة أو قيمة يدوية، ومرجعه: "
                          + (context.FormulaReference ?? "—"),
                    overtime
                        ? "No overtime days in the attendance daily for the variables period — the amount comes from another source (manual/formula), reference: "
                          + (context.FormulaReference ?? "—")
                        : "No absence/lateness days in the attendance daily for the variables period — it may come from missing days, unpaid leave or a manual value, reference: "
                          + (context.FormulaReference ?? "—")),
                AmountLine(context)
            };

        var settings = await EffectiveAttendanceAsync(context, ct);
        var weighted = new List<decimal>();
        var tierNotes = new List<string>();
        var consumed = 0m;
        foreach (var day in days)
        {
            if (!overtime) { weighted.Add(day.AbsenceHours); tierNotes.Add(""); continue; }
            var hours = day.OvertimeHours;
            var weight = hours * Math.Max(0, settings.OvertimeMultiplier);
            var note = "";
            if (settings.OvertimeTier2ThresholdHours is { } threshold
                && settings.OvertimeTier2Multiplier is { } tier2)
            {
                var first = Math.Min(hours, Math.Max(0, threshold - consumed));
                var second = hours - first;
                weight = first * Math.Max(0, settings.OvertimeMultiplier)
                         + second * Math.Max(0, tier2);
                if (second > 0)
                    note = $" (شريحة أولى {N(first)} س × {N(settings.OvertimeMultiplier)}"
                           + $" + شريحة ثانية {N(second)} س × {N(tier2)})";
            }
            consumed += hours;
            weight += day.WeekendOvertimeHours
                      * Math.Max(0, day.WeekendOvertimeMultiplier);
            weighted.Add(weight);
            tierNotes.Add(note);
        }
        var shares = PayrollAmountDetailAllocation.Allocate(context.Amount, weighted);
        var lines = new List<PayrollAmountDetailLine>();
        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var share = shares[i];
            var duration = overtime
                ? day.OvertimeHours + day.WeekendOvertimeHours : day.AbsenceHours;
            var weekend = overtime && day.WeekendOvertimeHours > 0
                ? $" + عطلة {N(day.WeekendOvertimeHours)} س × {N(day.WeekendOvertimeMultiplier)}"
                : "";
            var weekendEn = overtime && day.WeekendOvertimeHours > 0
                ? $" + weekend {N(day.WeekendOvertimeHours)} h × {N(day.WeekendOvertimeMultiplier)}"
                : "";
            lines.Add(new PayrollAmountDetailLine
            {
                Date = day.WorkDate,
                TitleAr = overtime ? "إضافي اليوم" : "غياب/تأخير اليوم",
                TitleEn = overtime ? "Day overtime" : "Day absence/lateness",
                InfoAr = $"دخول {Time(day.CheckIn)} · خروج {Time(day.CheckOut)} · "
                         + $"{(overtime ? "مدة الإضافي" : "مدة الغياب")} {N(duration)} س{weekend}{tierNotes[i]}"
                         + $" · ساعات موزونة {N(share.WeightedHours)}"
                         + $" · سعر الساعة {share.HourlyRate.ToString("0.0000", CultureInfo.InvariantCulture)}",
                InfoEn = $"In {Time(day.CheckIn)} · Out {Time(day.CheckOut)} · "
                         + $"{(overtime ? "Overtime" : "Absence")} {N(duration)} h{weekendEn}"
                         + $" · Weighted hours {N(share.WeightedHours)}"
                         + $" · Hourly rate {share.HourlyRate.ToString("0.0000", CultureInfo.InvariantCulture)}",
                Amount = share.Amount
            });
        }
        if (!overtime)
            lines.Add(Info(
                "سعر الساعة الفعلي = الرقم ÷ مجموع ساعات الغياب؛ أيام بلا صف أو إجازة غير مدفوعة إن دخلت الحساب فهي داخل الرقم لا في أسطر اليومية.",
                "Effective hourly rate = amount ÷ total absence hours; missing days or unpaid leave, if calculated, are inside the amount, not in daily rows."));
        return lines;
    }

    /// <summary>قاعدة الحضور الفعالة للموظف كما قرأها الحساب (وردية ثم سياسات البنود).</summary>
    private async Task<PayrollAttendanceSettings> EffectiveAttendanceAsync(
        Context context, CancellationToken ct)
    {
        var shiftPolicy = await _configuration.GetEmployeeAttendancePolicyAsync(
            context.EmployeeId, context.SalaryTo, ct);
        var items = await _configuration.ListItemsAsync(true, ct);
        var policies = await _configuration.ListItemPoliciesAsync(null, ct);
        return PayrollManualItems.ResolveAttendanceSettings(
            shiftPolicy, items, policies, context.SalaryTo);
    }

}
