using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// تفصيل بند معادلة وحدات العدّاد (عمولة البلصات): سطر لكل عملية تنفيذ
/// مرحَّلة غير معكوسة منسوبة للموظف في فترة المتغيرات — نفس شروط
/// METER_UNITS_TOTAL عند الحساب بالحرف — بتاريخها وعدد وحداتها وقيمة
/// الوحدة وقيمة العملية، بدل سطور الشرح العامة. قيمة الوحدة من معادلة
/// البند نفسها بتقييمها عند إجمالي الوحدات وعند صفر، لا مستنتجة من
/// الرقم المضغوط؛ والجزء الثابت من المعادلة سطر صريح إن وُجد.
/// </summary>
public sealed partial class PayrollAmountDetailService
{
    private sealed class MeterUnitRow
    {
        public DateOnly ExecutionDate { get; set; }
        public string ItemNameAr { get; set; } = "";
        public string? ItemNameEn { get; set; }
        public string? BookingNo { get; set; }
        public decimal MeterUnits { get; set; }
    }

    private async Task<IReadOnlyList<PayrollAmountDetailLine>?> MeterUnitsLinesAsync(
        System.Data.Common.DbConnection connection, Context context,
        CancellationToken ct)
    {
        var formulas = await _configuration.ListFormulasAsync(ct);
        var expression = ResolveMeterExpression(formulas, context.FormulaReference);
        if (expression is null
            || !PayrollFormulaService.ReferencedNames(expression)
                .Contains("METER_UNITS_TOTAL", StringComparer.OrdinalIgnoreCase))
            return null;

        var rows = (await connection.QueryAsync<MeterUnitRow>(
            new CommandDefinition("""
                SELECT be.execution_date AS ExecutionDate,
                    i.name_ar AS ItemNameAr, i.name_en AS ItemNameEn,
                    b.doc_no AS BookingNo, el.meter_units AS MeterUnits
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                JOIN items i ON i.id = el.item_id
                LEFT JOIN bookings b ON b.id = be.booking_id
                WHERE el.employee_id = @EmployeeId
                  AND be.status = 'posted'
                  AND NOT be.is_reversed
                  AND el.meter_units <> 0
                  AND be.execution_date BETWEEN @VariablesFrom AND @VariablesTo
                ORDER BY be.execution_date, el.id
                """, context, cancellationToken: ct))).ToList();
        var totalUnits = rows.Sum(r => r.MeterUnits);
        var (unitValue, constant) = MeterFormulaRate(expression, totalUnits);

        var lines = new List<PayrollAmountDetailLine>
        {
            new()
            {
                IsInfo = true,
                TitleAr = $"قيمة الوحدة {Rate(unitValue)} · إجمالي الوحدات {N(totalUnits)}",
                TitleEn = $"Unit value {Rate(unitValue)} · Total units {N(totalUnits)}",
                InfoAr = $"معادلة البند: {expression}",
                InfoEn = $"Item formula: {expression}",
                Amount = unitValue
            }
        };
        foreach (var row in rows)
            lines.Add(new PayrollAmountDetailLine
            {
                Date = row.ExecutionDate,
                TitleAr = row.ItemNameAr
                    + (row.BookingNo is null ? "" : $" · حجز {row.BookingNo}"),
                TitleEn = (row.ItemNameEn ?? row.ItemNameAr)
                    + (row.BookingNo is null ? "" : $" · Booking {row.BookingNo}"),
                InfoAr = $"عدد الوحدات {N(row.MeterUnits)} × قيمة الوحدة {Rate(unitValue)}",
                InfoEn = $"Units {N(row.MeterUnits)} × unit value {Rate(unitValue)}",
                Amount = Round2(row.MeterUnits * unitValue)
            });
        if (rows.Count == 0)
            lines.Add(Info(
                "لا عمليات تنفيذ مرحَّلة بوحدات عدّاد لهذا الموظف في فترة متغيرات الدورة.",
                "No posted executions with meter units for this employee in the variables period."));
        if (constant != 0m)
            lines.Add(new PayrollAmountDetailLine
            {
                TitleAr = "جزء ثابت من معادلة البند",
                TitleEn = "Fixed part of the item formula",
                InfoAr = "قيمة المعادلة عند صفر وحدات",
                InfoEn = "Formula value at zero units",
                Amount = Round2(constant)
            });
        // فرق تقريب أسطر العمليات وحده يُسوّى على آخر عملية حتى يطابق
        // المجموع قيمة المعادلة تماماً؛ أي فرق أكبر يبقى سطراً صريحاً.
        var computed = Round2(totalUnits * unitValue + constant);
        var residual = computed - lines.Where(l => !l.IsInfo).Sum(l => l.Amount);
        if (residual != 0m && Math.Abs(residual) <= 0.05m && rows.Count > 0)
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

    /// <summary>تعبير معادلة البند من مرجعه المخزن: أي مقطع يطابق كود معادلة.</summary>
    private static string? ResolveMeterExpression(
        IReadOnlyList<PayrollFormula> formulas, string? reference)
    {
        foreach (var segment in (reference ?? "")
                     .Split(';', '|')
                     .Select(s => s.Trim())
                     .Where(s => s.Length > 0))
        {
            var expression = ResolveExpression(formulas, segment);
            if (expression is not null) return expression;
        }
        return null;
    }

    /// <summary>قيمة الوحدة والجزء الثابت من المعادلة نفسها عند الإجمالي وصفر.</summary>
    private static (decimal UnitValue, decimal Constant) MeterFormulaRate(
        string expression, decimal totalUnits)
    {
        if (totalUnits <= 0) return (0m, 0m);
        try
        {
            var evaluator = new PayrollExpressionEvaluator();
            decimal At(decimal units)
            {
                var values = PayrollFormulaService.BaseVariables
                    .ToDictionary(v => v, _ => 0m, StringComparer.OrdinalIgnoreCase);
                values["METER_UNITS_TOTAL"] = units;
                return evaluator.Evaluate(expression, values);
            }
            var constant = At(0m);
            return ((At(totalUnits) - constant) / totalUnits, constant);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException
                                       or DivideByZeroException or OverflowException)
        {
            return (0m, 0m);
        }
    }
}
