using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء رسم الإدارة من تفصيل الرقم: كل عملية تحصيل بسطرها.</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>
    /// رسم إدارة على تحصيل الفرع: مكونات التحصيل الخمسة بنفس شروط مزوّد
    /// branch_collection (إيصالات شفتات مقفلة في فترة المتغيرات + صافي
    /// تسويات عملاء − تسويات دكتور خارجي + جلسات موظفين + تحميلات) سطوراً
    /// معلوماتية بعددها وقيمتها، والنسبة المطبقة، وسطر الرسم هو الرقم.
    /// </summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> AdminFeeLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var lines = new List<PayrollAmountDetailLine>();
        if (context.BranchId is not { } branchId)
        {
            lines.Add(Info("لا فرع للموظف/الدورة فتعذّر تفصيل تحصيل الفرع.",
                "No employee/run branch, so branch collection cannot be detailed."));
            lines.Add(AmountLine(context));
            return lines;
        }
        var components = await connection.QueryAsync<(
            string Component, DateOnly? Date, string? DocNo, decimal Amount)>(
            new CommandDefinition("""
                WITH closed_shifts AS (
                    SELECT s.id, s.opened_at, s.closed_at FROM cashier_shifts s
                    WHERE s.branch_id = @branchId AND s.closed_at IS NOT NULL
                      AND s.closed_at::date BETWEEN @VariablesFrom AND @VariablesTo
                ), parts AS (
                    SELECT 'receipts' AS component, v.doc_date::date AS op_date, v.doc_no, v.total_amount AS amount
                    FROM vouchers v JOIN closed_shifts cs ON cs.id = v.shift_id
                    WHERE v.voucher_type = 'receipt' AND v.status <> 'cancelled'
                      AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                                      WHERE bs.voucher_id = v.id)
                    UNION ALL
                    SELECT 'settlements', s.created_at::date, v.doc_no,
                        CASE WHEN cl.direction = 'collect' THEN cl.amount
                             WHEN cl.direction = 'refund' THEN -cl.amount
                             WHEN v.id IS NOT NULL THEN -v.total_amount ELSE 0 END
                    FROM customer_account_settlements s
                    LEFT JOIN customer_account_settlement_cash_lines cl
                           ON cl.settlement_id = s.id
                    LEFT JOIN vouchers v ON v.id = s.voucher_id
                    WHERE s.branch_id = @branchId
                      AND s.created_at::date BETWEEN @VariablesFrom AND @VariablesTo
                    UNION ALL
                    SELECT 'doctor', v.doc_date::date, v.doc_no, -v.total_amount FROM vouchers v
                    WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
                      AND v.is_shift_settlement AND v.status <> 'cancelled'
                      AND v.created_at::date BETWEEN @VariablesFrom AND @VariablesTo
                    UNION ALL
                    SELECT 'sessions', es.session_date, NULL, es.total_amount FROM employee_sessions es
                    WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
                      AND (EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = es.shift_id)
                           OR (es.shift_id IS NULL AND EXISTS (
                               SELECT 1 FROM closed_shifts cs
                               WHERE es.created_at >= cs.opened_at
                                 AND es.created_at <= cs.closed_at)))
                    UNION ALL
                    SELECT 'charges', bc.doc_date, bc.doc_no, bc.amount FROM booking_charges bc
                    JOIN closed_shifts cs ON cs.id = bc.shift_id
                    WHERE bc.branch_id = @branchId AND bc.status <> 'cancelled'
                )
                SELECT component AS Component, op_date AS Date, doc_no AS DocNo,
                    amount AS Amount FROM parts ORDER BY op_date, component
                """, new { branchId, context.VariablesFrom, context.VariablesTo },
                cancellationToken: ct));
        var labels = new Dictionary<string, (string Ar, string En)>
        {
            ["receipts"] = ("إيصالات قبض شفتات مقفلة", "Closed-shift receipts"),
            ["settlements"] = ("صافي تسويات العملاء", "Net customer settlements"),
            ["doctor"] = ("تسويات دكتور خارجي (خصم)", "External doctor settlements (deducted)"),
            ["sessions"] = ("جلسات موظفين", "Employee sessions"),
            ["charges"] = ("تحميلات على موظف/حساب", "Employee/account charges")
        };
        var collection = 0m;
        foreach (var component in components)
        {
            collection += component.Amount;
            var label = labels.GetValueOrDefault(component.Component,
                (component.Component, component.Component));
            lines.Add(new PayrollAmountDetailLine
            {
                Date = component.Date, IsInfo = true,
                TitleAr = label.Item1 + (component.DocNo is null ? "" : $" · {component.DocNo}"),
                TitleEn = label.Item2 + (component.DocNo is null ? "" : $" · {component.DocNo}"),
                InfoAr = "عملية تحصيل لا تدخل مجموع الرسم مباشرة",
                InfoEn = "Collection operation, excluded from the fee total directly",
                Amount = component.Amount
            });
        }
        var percent = ReferenceValue(context.FormulaReference,
                          PayrollBranchAdminFee.PercentVariable)
                      ?? await connection.ExecuteScalarAsync<decimal>(
                          new CommandDefinition("""
                              SELECT COALESCE((SELECT r.percent
                                               FROM payroll_branch_admin_rates r
                                               WHERE r.employee_id = @EmployeeId
                                                 AND r.branch_id = @branchId AND r.is_active
                                                 AND (r.effective_from IS NULL
                                                      OR r.effective_from <= @VariablesTo)
                                               ORDER BY r.effective_from DESC NULLS LAST
                                               LIMIT 1), 0)
                              """, new { context.EmployeeId, branchId, context.VariablesTo },
                              cancellationToken: ct));
        var storedCollection = ReferenceValue(context.FormulaReference,
            PayrollBranchAdminFee.CollectionVariable);
        lines.Add(new PayrollAmountDetailLine
        {
            IsInfo = true,
            TitleAr = $"تحصيل الفرع {N(storedCollection ?? collection)} × نسبة إدارة {N(percent)}%",
            TitleEn = $"Branch collection {N(storedCollection ?? collection)} × admin percent {N(percent)}%",
            InfoAr = storedCollection is null
                ? "التحصيل محسوب الآن من مكوناته أعلاه لفترة المتغيرات"
                : "التحصيل كما خُزن عند الحساب؛ المكونات أعلاه قراءة حالية لفترة المتغيرات",
            InfoEn = storedCollection is null
                ? "Collection computed now from its components above for the variables period"
                : "Collection as stored at calculation; components above are a current read of the variables period",
            Amount = storedCollection ?? collection
        });
        lines.Add(new PayrollAmountDetailLine
        {
            TitleAr = "رسم الإدارة", TitleEn = "Admin fee",
            InfoAr = "مرجع الحساب: " + (context.FormulaReference ?? "—"),
            InfoEn = "Calculation reference: " + (context.FormulaReference ?? "—"),
            Amount = context.Amount
        });
        return lines;
    }
}
