using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>أساس سعر الساعة وأيام الغياب بلا أسطر يومية كما حسبها المحرك.</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>أيام بلا صف كما يحسبها المحرك حرفياً (نافذة مقصوصة بالتعيين/الانتهاء واستثناءات القاعدة).</summary>
    private static List<DateOnly> MissingDates(Context context, AttendanceBasis basis,
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        HashSet<DateOnly> approvedDates, HashSet<DateOnly> unpaidDates,
        PayrollManualItems.MissingAbsenceRule rule)
    {
        var dates = new List<DateOnly>();
        if (!rule.Enabled || (rule.OnlyTimeManaged && !basis.TimeManaged)) return dates;
        var start = basis.HireDate is { } hire && hire > context.VariablesFrom
            ? hire : context.VariablesFrom;
        var end = basis.ServiceEndDate is { } serviceEnd && serviceEnd < context.VariablesTo
            ? serviceEnd : context.VariablesTo;
        var present = attendance.Select(x => x.WorkDate).ToHashSet();
        var weekend = PayrollProration.ParseWeekendDays(basis.Settings.WeekendDays)
                      ?? new HashSet<DayOfWeek> { DayOfWeek.Friday, DayOfWeek.Saturday };
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            if (present.Contains(day)) continue;
            if (rule.ExcludeWeekends && weekend.Contains(day.DayOfWeek)) continue;
            if (rule.ExcludeApprovedLeaves && approvedDates.Contains(day)) continue;
            if (unpaidDates.Contains(day)) continue;
            dates.Add(day);
        }
        return dates;
    }

    /// <summary>أيام إجازة غير مدفوعة محتسبة كما في المحرك: بلا ازدواج مع يومية غياب أو إجازة أخرى وبحد أيام الطلب.</summary>
    private static List<(DateOnly Date, PayrollLeaveRequest Leave)> UnpaidLeaveDates(
        Context context, IReadOnlyList<PayrollLeaveRequest> leaves,
        IReadOnlyList<PayrollAttendanceDaily> attendance)
    {
        var alreadyAbsent = attendance.Where(x => x.AbsenceHours > 0)
            .Select(x => x.WorkDate).ToHashSet();
        var counted = new HashSet<DateOnly>();
        var result = new List<(DateOnly, PayrollLeaveRequest)>();
        foreach (var leave in leaves.Where(l => !l.IsPaid &&
                     string.Equals(l.Status, "approved", StringComparison.OrdinalIgnoreCase)))
        {
            var start = leave.FromDate > context.VariablesFrom
                ? leave.FromDate : context.VariablesFrom;
            var end = leave.ToDate < context.VariablesTo ? leave.ToDate : context.VariablesTo;
            var leaveDays = 0m;
            for (var day = start; day <= end && leaveDays < leave.Days; day = day.AddDays(1))
            {
                if (alreadyAbsent.Contains(day) || !counted.Add(day)) continue;
                leaveDays += 1m;
                result.Add((day, leave));
            }
        }
        return result;
    }

    /// <summary>أساس سعر الساعة كما بناه حساب الدورة: بنود ثابتة منسَّبة وسياسات وملف موظف.</summary>
    private async Task<AttendanceBasis> LoadAttendanceBasisAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var items = await _configuration.ListItemsAsync(true, ct);
        var policies = await _configuration.ListItemPoliciesAsync(null, ct);
        var employeeItems = await _configuration.ListEmployeeItemsAsync(context.EmployeeId, ct);
        var shiftPolicy = await _configuration.GetEmployeeAttendancePolicyAsync(
            context.EmployeeId, context.SalaryTo, ct);
        var settings = PayrollManualItems.ResolveAttendanceSettings(
            shiftPolicy, items, policies, context.SalaryTo);
        var profile = await connection.QuerySingleOrDefaultAsync<(
            DateTime? HireDate, DateOnly? ServiceEndDate, decimal? HourlyRate,
            bool TimeManaged)>(new CommandDefinition("""
            SELECT e.hire_date AS HireDate, p.service_end_date AS ServiceEndDate,
                p.hourly_rate AS HourlyRate,
                COALESCE(p.time_management_enabled, false) AS TimeManaged
            FROM employees e
            LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
            WHERE e.id = @EmployeeId
            """, context, cancellationToken: ct));
        var hireDate = profile.HireDate is { } hire ? DateOnly.FromDateTime(hire) : (DateOnly?)null;
        var proration = PayrollProration.Calculate(context.SalaryFrom, context.SalaryTo,
            hireDate, profile.ServiceEndDate,
            PayrollProration.ResolveMethod(settings.ProrationMethod),
            PayrollProration.ParseWeekendDays(settings.WeekendDays));
        var commissionItemId = await connection.ExecuteScalarAsync<Guid?>(
            new CommandDefinition("""
                SELECT payroll_item_id FROM payroll_commission_settings
                WHERE id = 1 AND is_enabled
                """, cancellationToken: ct));
        var commissionActivated = commissionItemId is { } cid
            && employeeItems.Any(x => x.PayrollItemId == cid && x.IsActive);
        var basis = PayrollManualItems.ComputeBasis(items, employeeItems, policies,
            context.SalaryTo, proration.Factor, commissionActivated ? commissionItemId : null);
        var periodDays = Math.Max(1,
            context.SalaryTo.DayNumber - context.SalaryFrom.DayNumber + 1);
        var divisor = PayrollDayDeductionBases.ResolveDivisor(
            settings.DayDeductionBasis, settings.DayDeductionDivisor, periodDays);
        var basisSalary = string.Equals(
                PayrollAttendanceBases.Normalize(settings.AbsenceBasis),
                PayrollAttendanceBases.Insurable, StringComparison.OrdinalIgnoreCase)
            ? basis.InsurableFixed : basis.ContractGross;
        var explicitRate = profile.HourlyRate is > 0;
        var hourly = explicitRate ? profile.HourlyRate!.Value
            : settings.HoursPerDay > 0 ? basisSalary / divisor / settings.HoursPerDay : 0m;
        // (0295) مفتاح خصم التأخير: من الوردية، وتغليه سياسة بند خصم التأخير.
        var latenessEnabled = PayrollManualItems.ResolveLatenessEnabled(
            await _configuration.GetEmployeeLatenessDeductionEnabledAsync(
                context.EmployeeId, context.SalaryTo, ct),
            items, policies, context.SalaryTo);
        return new AttendanceBasis(settings, hourly, basisSalary, divisor,
            basis.ContractGross, explicitRate, items, policies, hireDate,
            profile.ServiceEndDate, profile.TimeManaged, latenessEnabled);
    }

}
