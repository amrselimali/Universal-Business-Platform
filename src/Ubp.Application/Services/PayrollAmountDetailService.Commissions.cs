using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء العمولات والسلف/الجزاءات من تفصيل الرقم.</summary>
public sealed partial class PayrollAmountDetailService
{
    private sealed class CommissionRow
    {
        public DateOnly ExecutionDate { get; set; }
        public string ItemNameAr { get; set; } = "";
        public string? CategoryNameAr { get; set; }
        public string? BookingNo { get; set; }
        public decimal Quantity { get; set; }
        public decimal Revenue { get; set; }
        public string? Method { get; set; }
        public decimal? ProfitPercent { get; set; }
        public decimal? EmployeePercent { get; set; }
        public decimal? UnitValue { get; set; }
        public decimal? MaxPercentOfRevenue { get; set; }
        public decimal? MaxAmount { get; set; }
        public decimal? UncappedAmount { get; set; }
        public decimal Amount { get; set; }
        public string Status { get; set; } = "";
        public string? RuleScope { get; set; }
        public decimal BookingRemaining { get; set; }
        public bool HasException { get; set; }
    }

    /// <summary>
    /// عمولات بكل عملية من دفتر العمولات: المحتسبة في هذه الدورة تدخل
    /// المجموع، والمعلّقة/المستبعدة في فترة المتغيرات تظهر معلوماتية
    /// بحالتها وسببها بلا دخول المجموع. كل عملية بتاريخ تنفيذها وصنفها
    /// وتصنيفها وكمية/إيراد ونسبها المطبقة واستثناء الموظف إن وُجد وحالة
    /// تحصيل حجزها وقيمة عمولتها. تسويات يدوية على بند العمولة بسطورها.
    /// </summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> CommissionLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<CommissionRow>(
            new CommandDefinition("""
                SELECT e.execution_date AS ExecutionDate, i.name_ar AS ItemNameAr,
                    c.name_ar AS CategoryNameAr, b.doc_no AS BookingNo,
                    e.quantity AS Quantity, e.revenue AS Revenue, e.method AS Method,
                    e.profit_percent AS ProfitPercent,
                    e.employee_percent AS EmployeePercent, e.unit_value AS UnitValue,
                    e.max_percent_of_revenue AS MaxPercentOfRevenue,
                    e.max_amount AS MaxAmount, e.uncapped_amount AS UncappedAmount,
                    e.amount AS Amount, e.status AS Status, e.rule_scope AS RuleScope,
                    GREATEST(b.total_amount - b.deposit_amount
                        - COALESCE(p.paid_amount, 0) - b.settled_amount, 0)
                        AS BookingRemaining,
                    (EXISTS (SELECT 1 FROM payroll_commission_employee_exceptions x
                             WHERE x.employee_id = e.employee_id
                               AND x.item_id = e.item_id AND x.is_active)
                     OR EXISTS (SELECT 1
                                FROM payroll_commission_employee_category_exceptions x
                                WHERE x.employee_id = e.employee_id
                                  AND x.category_id = e.category_id AND x.is_active))
                        AS HasException
                FROM payroll_commission_entries e
                JOIN items i ON i.id = e.item_id
                LEFT JOIN item_categories c ON c.id = e.category_id
                JOIN bookings b ON b.id = e.booking_id
                LEFT JOIN (SELECT booking_id, SUM(amount) AS paid_amount
                           FROM booking_payments GROUP BY booking_id) p
                       ON p.booking_id = b.id
                WHERE e.employee_id = @EmployeeId
                  AND COALESCE(e.payroll_item_id, @GeneralCommissionItemId) = @ItemId
                  AND (@BranchId::uuid IS NULL OR e.branch_id = @BranchId)
                  AND ((e.status = 'included' AND e.payroll_run_id = @RunId)
                       OR (e.status <> 'included'
                           AND e.execution_date BETWEEN @VariablesFrom AND @VariablesTo))
                ORDER BY e.execution_date, e.id
                """, context, cancellationToken: ct))).ToList();
        var tolerance = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
                SELECT COALESCE((SELECT collection_tolerance
                                 FROM payroll_commission_settings WHERE id = 1), 0)
                """, cancellationToken: ct));
        var lines = rows.Select(row =>
        {
            var included = row.Status == PayrollCommissionEntryStatuses.Included;
            var collected = PayrollCommissionMath.IsCollected(
                row.BookingRemaining, tolerance);
            var calcAr = row.Method switch
            {
                PayrollCommissionMethods.Quantity =>
                    $"كمية {N(row.Quantity)} × قيمة وحدة {N(row.UnitValue ?? 0)}",
                PayrollCommissionMethods.Both =>
                    $"كمية {N(row.Quantity)} × {N(row.UnitValue ?? 0)}"
                    + $" + إيراد {N(row.Revenue)} × ربح {N(row.ProfitPercent ?? 0)}%"
                    + $" × موظف {N(row.EmployeePercent ?? 0)}%",
                _ => $"إيراد {N(row.Revenue)} × ربح {N(row.ProfitPercent ?? 0)}%"
                     + $" × موظف {N(row.EmployeePercent ?? 0)}%"
            };
            var calcEn = row.Method switch
            {
                PayrollCommissionMethods.Quantity =>
                    $"Qty {N(row.Quantity)} × unit {N(row.UnitValue ?? 0)}",
                PayrollCommissionMethods.Both =>
                    $"Qty {N(row.Quantity)} × {N(row.UnitValue ?? 0)}"
                    + $" + revenue {N(row.Revenue)} × profit {N(row.ProfitPercent ?? 0)}%"
                    + $" × employee {N(row.EmployeePercent ?? 0)}%",
                _ => $"Revenue {N(row.Revenue)} × profit {N(row.ProfitPercent ?? 0)}%"
                     + $" × employee {N(row.EmployeePercent ?? 0)}%"
            };
            // الحد الأقصى (0298): نسبة من إيراد العملية، ويبين التفصيل
            // النسبة والإيراد والحد المحسوب والقيمة قبل الحد صراحة.
            var capped = row.MaxAmount is { } cap
                && row.UncappedAmount is { } uncapped
                && Math.Abs(uncapped) > cap;
            var capAr = row.MaxPercentOfRevenue is { } capPercent
                ? $" · {(capped ? "طُبق" : "الحد الأقصى")} {N(capPercent)}% من قيمة الإيراد"
                  + $" {N(row.Revenue)} = {N(row.MaxAmount ?? 0)}"
                  + $" (قبل الحد {N(row.UncappedAmount ?? row.Amount)})" : "";
            var capEn = row.MaxPercentOfRevenue is { } capPercentEn
                ? $" · {(capped ? "Maximum" : "Cap")} {N(capPercentEn)}% of revenue"
                  + $" {N(row.Revenue)} = {N(row.MaxAmount ?? 0)}"
                  + $" (before cap {N(row.UncappedAmount ?? row.Amount)})"
                  + (capped ? " applied" : "") : "";
            var statusAr = row.Status switch
            {
                PayrollCommissionEntryStatuses.Included => "محتسبة في الدورة",
                PayrollCommissionEntryStatuses.HeldUncollected => "معلّقة لعدم اكتمال التحصيل",
                PayrollCommissionEntryStatuses.HeldUnlisted => "معلّقة: الصنف بلا قاعدة عمولة",
                PayrollCommissionEntryStatuses.Excluded => "مستبعدة",
                _ => row.Status
            };
            var statusEn = row.Status switch
            {
                PayrollCommissionEntryStatuses.Included => "Included in the run",
                PayrollCommissionEntryStatuses.HeldUncollected => "Held: not fully collected",
                PayrollCommissionEntryStatuses.HeldUnlisted => "Held: item has no commission rule",
                PayrollCommissionEntryStatuses.Excluded => "Excluded",
                _ => row.Status
            };
            return new PayrollAmountDetailLine
            {
                Date = row.ExecutionDate, IsInfo = !included,
                TitleAr = row.ItemNameAr
                          + (row.CategoryNameAr is null ? "" : $" ({row.CategoryNameAr})")
                          + (row.BookingNo is null ? "" : $" · حجز {row.BookingNo}"),
                TitleEn = row.ItemNameAr
                          + (row.CategoryNameAr is null ? "" : $" ({row.CategoryNameAr})")
                          + (row.BookingNo is null ? "" : $" · Booking {row.BookingNo}"),
                InfoAr = $"{calcAr} · قاعدة {(row.RuleScope == "category" ? "تصنيف" : "صنف")}"
                         + (row.HasException ? " · باستثناء خاص بالموظف" : "")
                         + capAr
                         + $" · التحصيل {(collected ? "مكتمل" : $"متبقٍ {N(row.BookingRemaining)}")}"
                         + $" · {statusAr}",
                InfoEn = $"{calcEn} · {(row.RuleScope == "category" ? "Category" : "Item")} rule"
                         + (row.HasException ? " · employee exception applied" : "")
                         + capEn
                         + $" · Collection {(collected ? "complete" : $"remaining {N(row.BookingRemaining)}")}"
                         + $" · {statusEn}",
                Amount = row.Amount
            };
        }).ToList();
        lines.AddRange(await AdjustmentLinesAsync(connection, context, ct));
        if (lines.Count == 0)
            lines.Add(Info(
                "لا عمليات في دفتر العمولات لهذا الموظف في الدورة/فترة المتغيرات — الرقم من مصدر آخر ومرجعه: "
                + (context.FormulaReference ?? "—"),
                "No commission ledger operations for this employee in the run/variables period — the amount comes from another source, reference: "
                + (context.FormulaReference ?? "—")));
        return lines;
    }

    /// <summary>
    /// سلفة/جزاء بسطور استهلاك هذه الدورة نفسها (تسويات origin=engine على
    /// الدورة): تاريخ المستند ورقمه وقسطه المستحق وقيمته، ومجموعها هو
    /// الخصم نفسه. بلا استهلاك مسجل تُعرض التسويات اليدوية على البند
    /// وملاحظة بسبب تعذّر التفصيل.
    /// </summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> SettlementLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        if (string.Equals(context.ItemCode, "EMPLOYEE_SESSION_DEDUCTION",
                StringComparison.OrdinalIgnoreCase))
            return await EmployeeSessionLinesAsync(connection, context, ct);
        var isLoan = string.Equals(context.ItemCode, "LOAN_DEDUCTION",
            StringComparison.OrdinalIgnoreCase);
        var rows = await connection.QueryAsync<(
            DateOnly? DocDate, string? DocNo, DateOnly? DueDate, int? InstallmentNo,
            decimal? SourceAmount, decimal Amount)>(
            new CommandDefinition(isLoan ? """
                SELECT a.doc_date::date AS DocDate, a.doc_no AS DocNo,
                    i.due_date AS DueDate, i.no AS InstallmentNo,
                    a.amount AS SourceAmount, s.amount AS Amount
                FROM employee_advance_settlements s
                JOIN employee_advances a ON a.id = s.advance_id
                LEFT JOIN employee_advance_installments i ON i.id = s.installment_id
                WHERE s.payroll_run_id = @RunId AND s.origin = 'engine'
                  AND s.employee_id = @EmployeeId
                ORDER BY i.due_date NULLS LAST, a.doc_date, s.id
                """ : """
                SELECT p.doc_date::date AS DocDate, p.doc_no AS DocNo,
                    i.due_date AS DueDate, i.no AS InstallmentNo,
                    p.amount AS SourceAmount, s.amount AS Amount
                FROM employee_advance_settlements s
                JOIN employee_penalties p ON p.source_line_id = s.source_line_id
                LEFT JOIN employee_penalty_installments i ON i.id = s.installment_id
                WHERE s.payroll_run_id = @RunId AND s.origin = 'engine'
                  AND s.employee_id = @EmployeeId AND s.source_line_id IS NOT NULL
                ORDER BY i.due_date NULLS LAST, p.doc_date, s.id
                """, context, cancellationToken: ct));
        var lines = rows.Select(r => new PayrollAmountDetailLine
        {
            Date = r.DueDate ?? r.DocDate,
            TitleAr = $"{(isLoan ? "سلفة" : "جزاء")} {r.DocNo ?? ""}".Trim(),
            TitleEn = $"{(isLoan ? "Advance" : "Penalty")} {r.DocNo ?? ""}".Trim(),
            InfoAr = $"مستند {r.DocDate:yyyy-MM-dd} · أصل {N(r.SourceAmount ?? 0)}"
                     + (r.InstallmentNo is null
                         ? " · بلا خطة تقسيط: المتبقي كاملاً"
                         : $" · قسط {r.InstallmentNo} مستحق {r.DueDate:yyyy-MM-dd}"),
            InfoEn = $"Document {r.DocDate:yyyy-MM-dd} · Principal {N(r.SourceAmount ?? 0)}"
                     + (r.InstallmentNo is null
                         ? " · No installment plan: full remaining"
                         : $" · Installment {r.InstallmentNo} due {r.DueDate:yyyy-MM-dd}"),
            Amount = r.Amount
        }).ToList();
        lines.AddRange(await AdjustmentLinesAsync(connection, context, ct));
        if (lines.Count == 0)
        {
            lines.Add(Info(
                "لا سطور استهلاك مسجلة لهذه الدورة — قد يكون الخصم قيمة يدوية/معادلة، ومرجعه: "
                + (context.FormulaReference ?? "—"),
                "No consumption lines recorded for this run — the deduction may be manual/formula, reference: "
                + (context.FormulaReference ?? "—")));
            lines.Add(AmountLine(context));
        }
        return lines;
    }
}
