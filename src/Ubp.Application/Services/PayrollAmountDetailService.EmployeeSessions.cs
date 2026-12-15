using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء من PayrollAmountDetailService — تفصيل خصم جلسات الموظفين (0301).</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>
    /// خصم جلسات الموظفين بسطور استهلاك هذه الدورة نفسها: كل جلسة بتاريخها
    /// واسم صنفها وكميتها وقيمتها، ومجموعها هو الخصم نفسه.
    /// </summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> EmployeeSessionLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(
            DateOnly SessionDate, string? DocNo, string ItemName,
            decimal Quantity, decimal TotalAmount, decimal Amount)>(
            new CommandDefinition("""
                SELECT es.session_date AS SessionDate, es.doc_no AS DocNo,
                    es.item_name AS ItemName, es.quantity AS Quantity,
                    es.total_amount AS TotalAmount, s.amount AS Amount
                FROM employee_advance_settlements s
                JOIN employee_sessions es ON es.id = s.employee_session_id
                WHERE s.payroll_run_id = @RunId AND s.origin = 'engine'
                  AND s.employee_id = @EmployeeId
                ORDER BY es.session_date, es.created_at, s.id
                """, context, cancellationToken: ct));
        var lines = rows.Select(r => new PayrollAmountDetailLine
        {
            Date = r.SessionDate,
            TitleAr = $"جلسة {r.ItemName} {r.DocNo ?? ""}".Trim(),
            TitleEn = $"Session {r.ItemName} {r.DocNo ?? ""}".Trim(),
            InfoAr = $"تاريخ الجلسة {r.SessionDate:yyyy-MM-dd} · كمية {N(r.Quantity)}"
                     + $" · قيمة الجلسة {N(r.TotalAmount)}",
            InfoEn = $"Session date {r.SessionDate:yyyy-MM-dd} · Quantity {N(r.Quantity)}"
                     + $" · Session value {N(r.TotalAmount)}",
            Amount = r.Amount
        }).ToList();
        lines.AddRange(await AdjustmentLinesAsync(connection, context, ct));
        if (lines.Count == 0)
        {
            lines.Add(Info(
                "لا جلسات مستهلكة مسجلة لهذه الدورة — مرجع الحساب: "
                + (context.FormulaReference ?? "—"),
                "No consumed sessions recorded for this run — calculation reference: "
                + (context.FormulaReference ?? "—")));
            lines.Add(AmountLine(context));
        }
        return lines;
    }
}
