using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// تفصيل بند «ساعات العمل»: سطر لكل يوم عمل في فترة المتغيرات — التاريخ
/// (وتحته اسم اليوم في الواجهة) والدخول والخروج وساعات اليوم وسعر الساعة
/// وقيمة اليوم — بدل سطور الشرح العامة. البند يُعرف بمعادلته المخزنة إن
/// استعملت WORKED_HOURS (ساعات الحضور اليومية كما بناها الحساب) أو باسمه،
/// وسعر الساعة من المعادلة نفسها بتقييمها بمدخلاتها الحقيقية (قيمتها عند
/// إجمالي الساعات ناقص قيمتها عند صفر، مقسوماً على الإجمالي) لا مستنتجاً
/// من الرقم المضغوط؛ وإن تعذّر تقييمها فبسعر ساعة أساس الحضور الحقيقي.
/// </summary>
public sealed partial class PayrollAmountDetailService
{
    private async Task<IReadOnlyList<PayrollAmountDetailLine>?> WorkedHoursLinesAsync(
        System.Data.Common.DbConnection connection, Context context, string code,
        CancellationToken ct)
    {
        var formulas = await _configuration.ListFormulasAsync(ct);
        var formulaCode = (context.FormulaReference ?? "")
            .Split(';', '|')[0].Trim();
        var expression = ResolveExpression(formulas, formulaCode);
        var byName = code.Contains("HOURS", StringComparison.Ordinal)
            || (context.ItemNameAr ?? "").Contains("ساعات العمل", StringComparison.Ordinal)
            || (context.ItemNameEn ?? "").Contains("worked hours",
                StringComparison.OrdinalIgnoreCase);
        var usesWorked = expression is not null
            && PayrollFormulaService.ReferencedNames(expression)
                .Contains("WORKED_HOURS", StringComparer.OrdinalIgnoreCase);
        if (!usesWorked && !byName) return null;

        var basis = await LoadAttendanceBasisAsync(connection, context, ct);
        var attendance = (await connection.QueryAsync<PayrollAttendanceDaily>(
            new CommandDefinition("""
                SELECT id AS Id, employee_id AS EmployeeId, work_date AS WorkDate,
                    worked_hours AS WorkedHours, check_in AS CheckIn,
                    check_out AS CheckOut, status AS Status
                FROM attendance_daily
                WHERE employee_id = @EmployeeId AND worked_hours > 0
                  AND work_date BETWEEN @VariablesFrom AND @VariablesTo
                ORDER BY work_date
                """, context, cancellationToken: ct))).ToList();
        var totalHours = attendance.Sum(d => d.WorkedHours);
        var (rate, constant) = FormulaRate(expression, basis, totalHours);

        var lines = new List<PayrollAmountDetailLine>
        {
            new()
            {
                IsInfo = true,
                TitleAr = $"سعر الساعة {Rate(rate)} · إجمالي ساعات العمل {N(totalHours)} س",
                TitleEn = $"Hourly rate {Rate(rate)} · Total worked hours {N(totalHours)} h",
                InfoAr = expression is not null
                    ? $"معادلة البند: {expression}"
                    : basis.ExplicitRate
                        ? "سعر ساعة صريح مضبوط في ملف الموظف"
                        : $"أساس {N(basis.BasisSalary)} ÷ {basis.DivisorDays} يوم"
                          + $" ÷ {N(basis.Settings.HoursPerDay)} ساعة يوم عمل",
                InfoEn = expression is not null
                    ? $"Item formula: {expression}"
                    : basis.ExplicitRate
                        ? "Explicit hourly rate set in the employee file"
                        : $"Basis {N(basis.BasisSalary)} ÷ {basis.DivisorDays} days"
                          + $" ÷ {N(basis.Settings.HoursPerDay)} work hours/day",
                Amount = rate
            }
        };
        foreach (var day in attendance)
            lines.Add(new PayrollAmountDetailLine
            {
                Date = day.WorkDate,
                TitleAr = "ساعات عمل اليوم", TitleEn = "Day worked hours",
                InfoAr = $"دخول {Time(day.CheckIn)} · خروج {Time(day.CheckOut)} · "
                         + $"ساعات اليوم {N(day.WorkedHours)} س × سعر الساعة {Rate(rate)}",
                InfoEn = $"In {Time(day.CheckIn)} · Out {Time(day.CheckOut)} · "
                         + $"Day hours {N(day.WorkedHours)} h × hourly rate {Rate(rate)}",
                Amount = Round2(day.WorkedHours * rate)
            });
        if (attendance.Count == 0)
            lines.Add(Info("لا أيام عمل في يومية الحضور لفترة متغيرات الدورة.",
                "No worked days in the attendance daily for the variables period."));
        if (constant != 0m)
            lines.Add(new PayrollAmountDetailLine
            {
                TitleAr = "جزء ثابت من معادلة البند",
                TitleEn = "Fixed part of the item formula",
                InfoAr = "قيمة المعادلة عند صفر ساعات عمل",
                InfoEn = "Formula value at zero worked hours",
                Amount = Round2(constant)
            });
        // فرق تقريب أسطر الأيام وحده يُسوّى على آخر يوم حتى يطابق المجموع
        // قيمة المعادلة تماماً؛ أي فرق أكبر يبقى سطراً صريحاً في الواجهة.
        var computed = Round2(totalHours * rate + constant);
        var residual = computed - lines.Where(l => !l.IsInfo).Sum(l => l.Amount);
        if (residual != 0m && Math.Abs(residual) <= 0.05m && attendance.Count > 0)
        {
            var index = lines.FindLastIndex(l => l.Date is not null);
            var last = lines[index];
            lines[index] = new PayrollAmountDetailLine
            {
                Date = last.Date, TitleAr = last.TitleAr, TitleEn = last.TitleEn,
                InfoAr = last.InfoAr, InfoEn = last.InfoEn,
                Amount = last.Amount + residual
            };
        }
        lines.AddRange(await AdjustmentLinesAsync(connection, context, ct));
        return lines;
    }

    /// <summary>تعبير المعادلة بسلسلتها: أكواد معادلات أخرى تُستبدل بتعبيراتها.</summary>
    private static string? ResolveExpression(
        IReadOnlyList<PayrollFormula> formulas, string formulaCode)
    {
        var byCode = formulas.ToDictionary(f => f.Code, f => f.Expression,
            StringComparer.OrdinalIgnoreCase);
        if (!byCode.TryGetValue(formulaCode, out var expression)) return null;
        for (var depth = 0; depth < 10; depth++)
        {
            var nested = PayrollFormulaService.ReferencedNames(expression)
                .Where(n => byCode.ContainsKey(n)).ToList();
            if (nested.Count == 0) return expression;
            foreach (var name in nested)
                expression = System.Text.RegularExpressions.Regex.Replace(
                    expression, $@"\b{name}\b", $"({byCode[name]})",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        return expression;
    }

    /// <summary>سعر الساعة والجزء الثابت من المعادلة بمدخلاتها الحقيقية، أو سعر الأساس.</summary>
    private static (decimal Rate, decimal Constant) FormulaRate(
        string? expression, AttendanceBasis basis, decimal totalHours)
    {
        if (expression is null || totalHours <= 0) return (basis.HourlyRate, 0m);
        try
        {
            var evaluator = new PayrollExpressionEvaluator();
            decimal At(decimal hours) => evaluator.Evaluate(expression,
                new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                {
                    ["BASE"] = basis.ProratedGross,
                    ["GROSS"] = basis.ProratedGross,
                    ["CONTRACT_GROSS"] = basis.ProratedGross,
                    ["WORKED_HOURS"] = hours,
                    ["HOURLY_RATE"] = basis.HourlyRate,
                    ["OVERTIME_HOURS"] = 0m, ["ABSENCE_HOURS"] = 0m,
                    ["ADJUSTMENTS"] = 0m, ["DEDUCTIONS"] = 0m,
                    ["LOAN_DEDUCTION"] = 0m, ["PENALTY_DEDUCTION"] = 0m,
                    ["ABSENCE_DEDUCTION"] = 0m, ["OVERTIME_AMOUNT"] = 0m,
                    [PayrollBranchAdminFee.PercentVariable] = 0m
                });
            var constant = At(0m);
            return ((At(totalHours) - constant) / totalHours, constant);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException
                                       or DivideByZeroException or OverflowException)
        {
            return (basis.HourlyRate, 0m);
        }
    }
}
