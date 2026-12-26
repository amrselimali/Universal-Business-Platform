using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>جزء رسم الإدارة من تفصيل الرقم: كل عملية تحصيل بسطرها.</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>
    /// رسم إدارة على تحصيل الفرع: مكونا التحصيل بنفس منطق «تحصيلات
    /// الشفتات» الذي أصبح عليه مزوّد branch_collection بقرار 2026-12-26
    /// (إيصالات نوافذ الشفتات المفتوحة داخل فترة المتغيرات وسند تسوية
    /// العميلة بالسالب + جلسات الموظفين المرتبطة) سطوراً معلوماتية،
    /// والنسبة المطبقة، وسطر الرسم هو الرقم.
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
            new CommandDefinition($"""
                WITH {ShiftCollectionsSql.DisplayedShiftsCte("@VariablesFrom", "@VariablesTo")},
                parts AS (
                    SELECT 'receipts' AS component, v.doc_date::date AS op_date, v.doc_no,
                        CASE WHEN EXISTS (SELECT 1 FROM customer_account_settlements bs
                                          WHERE bs.voucher_id = v.id)
                             THEN -v.total_amount ELSE v.total_amount END AS amount
                    FROM displayed d
                    JOIN vouchers v ON v.branch_id = d.branch_id
                       AND v.voucher_type = 'receipt' AND v.status <> 'cancelled'
                       AND ((v.created_at >= d.opened_at
                             AND (d.closed_at IS NULL OR v.created_at <= d.closed_at))
                            OR (v.shift_id = d.id
                                AND v.receipt_type IN ('REVERSAL', 'ADJUSTED')))
                    UNION ALL
                    SELECT 'sessions', es.session_date, es.doc_no, es.total_amount
                    FROM displayed d
                    JOIN employee_sessions es ON es.branch_id = d.branch_id
                       AND es.shift_id = d.id AND es.status <> 'cancelled'
                )
                SELECT component AS Component, op_date AS Date, doc_no AS DocNo,
                    amount AS Amount FROM parts ORDER BY op_date, component
                """, new { branchId, context.VariablesFrom, context.VariablesTo },
                cancellationToken: ct));
        var labels = new Dictionary<string, (string Ar, string En)>
        {
            ["receipts"] = ("إيصالات قبض في نوافذ الشفتات", "Receipts in shift windows"),
            ["sessions"] = ("جلسات موظفين", "Employee sessions")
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
