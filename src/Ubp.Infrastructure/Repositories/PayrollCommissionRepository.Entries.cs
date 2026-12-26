using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء دفتر العمولة من PayrollCommissionRepository (0287).</summary>
public sealed partial class PayrollCommissionRepository
{
    /// <summary>
    /// مرشحو عمولة موظف في دورة: سطور تنفيذ مرحَّلة منسوبة له (نفس شروط
    /// مزوّد التنفيذ: posted وبلا معكوس، وفرع الموظف إن وُجد) بتاريخ تنفيذ
    /// داخل نافذة متغيرات الدورة **فقط** — لا سطر قبل بدايتها ولا بعد
    /// نهايتها، فلا يُصرف رصيد معلّق من فترة سابقة داخل دورة لاحقة (0299).
    /// المعلّق داخل الفترة (صنف بلا قاعدة أو غير محصّل) يبقى مرشحاً ويتحرر
    /// عند تحقق شرطه، والمحتسبة في دورة أخرى مستبعدة دائماً (لا حساب مزدوج)،
    /// والمحتسبة في هذه الدورة نفسها تعود مرشحة لإعادة الحساب بلا ازدواج.
    /// </summary>
    public async Task<IReadOnlyList<PayrollCommissionCandidate>> ListCandidatesAsync(
        Guid employeeId, Guid? branchId, DateOnly from, DateOnly to, Guid runId,
        string revenueBasis, CancellationToken ct = default)
    {
        var revenue = string.Equals(revenueBasis, PayrollCommissionRevenueBases.Total,
            StringComparison.OrdinalIgnoreCase)
            ? "COALESCE(el.total_amount, el.net_amount, 0)"
            : "COALESCE(el.net_amount, el.total_amount, 0)";
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCommissionCandidate>(
            new CommandDefinition($"""
                SELECT el.id AS ExecutionLineId, el.employee_id AS EmployeeId,
                       el.item_id AS ItemId, i.code AS ItemCode,
                       i.name_ar AS ItemNameAr, i.category_id AS CategoryId,
                       be.booking_id AS BookingId,
                       b.doc_no AS BookingNo, be.branch_id AS BranchId,
                       be.execution_date AS ExecutionDate,
                       el.quantity AS Quantity, el.meter_units AS MeterUnits,
                       {revenue} AS Revenue,
                       COALESCE(bal.remaining_amount, 0) AS BookingRemaining,
                       e.status AS ExistingStatus, e.notes AS ExistingNotes
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                JOIN bookings b ON b.id = be.booking_id
                JOIN items i ON i.id = el.item_id
                LEFT JOIN v_customer_booking_balances bal ON bal.booking_id = b.id
                LEFT JOIN payroll_commission_entries e
                       ON e.execution_line_id = el.id
                WHERE el.employee_id = @employeeId
                  -- عمولة التنفيذ في أي فرع مرتبط تدخل دورة الأساسي مرة واحدة (0327)
                  AND (NOT EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = @employeeId)
                       OR EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = @employeeId AND eb.branch_id = be.branch_id))
                  AND NOT be.is_reversed
                  -- عكسي تصحيح جهاز الجلسة (معدّله على جهاز آخر) لا يسترد عمولة:
                  -- المعدّل وحده يمثل الجلسة بتاريخها الأصلي، فلا تتغير عمولتها.
                  AND NOT (be.execution_type = 'REVERSAL' AND EXISTS (
                        SELECT 1 FROM booking_executions adj
                        JOIN booking_execution_lines al ON al.execution_id = adj.id
                        WHERE adj.parent_execution_id = be.parent_execution_id
                          AND adj.execution_type = 'ADJUSTED'
                          AND al.metered_asset_id IS DISTINCT FROM el.metered_asset_id))
                  AND be.status = 'posted'
                  -- نطاق الدورة: لا سطر قبل بداية فترة المتغيرات ولا بعد نهايتها،
                  -- فلا يُصرف رصيد معلّق من فترة سابقة داخل دورة لاحقة (0299).
                  AND be.execution_date BETWEEN @from AND @to
                  AND (e.id IS NULL
                       OR e.status <> 'included'
                       OR e.payroll_run_id = @runId)
                ORDER BY be.execution_date, el.id
                """, new { employeeId, branchId, from, to, runId },
                cancellationToken: ct))).ToList();
    }

    /// <summary>كتابة/تحديث صف دفتر سطر التنفيذ بلقطة حسابه وحالته (فريد بالسطر).</summary>
    public async Task UpsertEntryAsync(PayrollCommissionEntry entry,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_commission_entries
                (id, execution_line_id, employee_id, item_id, category_id, booking_id,
                 branch_id, execution_date, quantity, revenue, method, profit_percent,
                 employee_percent, unit_value, max_percent_of_revenue, max_amount,
                 uncapped_amount,
                 amount, status, payroll_run_id,
                 rule_scope, rule_id, payroll_item_id, included_at, notes, updated_at)
            VALUES (@id, @ExecutionLineId, @EmployeeId, @ItemId, @CategoryId, @BookingId,
                    @BranchId, @ExecutionDate, @Quantity, @Revenue, @Method, @ProfitPercent,
                    @EmployeePercent, @UnitValue, @MaxPercentOfRevenue, @MaxAmount,
                    @UncappedAmount,
                    @Amount, @Status, @PayrollRunId,
                    @RuleScope, @RuleId, @PayrollItemId,
                    CASE WHEN @Status = 'included' THEN now() END, @Notes, now())
            ON CONFLICT (execution_line_id) DO UPDATE SET
                quantity = EXCLUDED.quantity, revenue = EXCLUDED.revenue,
                method = EXCLUDED.method, profit_percent = EXCLUDED.profit_percent,
                employee_percent = EXCLUDED.employee_percent,
                unit_value = EXCLUDED.unit_value,
                max_percent_of_revenue = EXCLUDED.max_percent_of_revenue,
                max_amount = EXCLUDED.max_amount,
                uncapped_amount = EXCLUDED.uncapped_amount, amount = EXCLUDED.amount,
                status = EXCLUDED.status, payroll_run_id = EXCLUDED.payroll_run_id,
                rule_scope = EXCLUDED.rule_scope, rule_id = EXCLUDED.rule_id,
                payroll_item_id = EXCLUDED.payroll_item_id,
                category_id = EXCLUDED.category_id,
                included_at = CASE WHEN EXCLUDED.status = 'included'
                                   THEN now() ELSE NULL END,
                notes = EXCLUDED.notes, updated_at = now()
            """, new
        {
            id = entry.Id == Guid.Empty ? Guid.CreateVersion7() : entry.Id,
            entry.ExecutionLineId, entry.EmployeeId, entry.ItemId, entry.BookingId,
            entry.BranchId, entry.ExecutionDate, entry.Quantity, entry.Revenue,
            entry.Method, entry.ProfitPercent, entry.EmployeePercent, entry.UnitValue,
            entry.MaxPercentOfRevenue, entry.MaxAmount, entry.UncappedAmount,
            entry.Amount, entry.Status, entry.PayrollRunId, entry.RuleScope, entry.RuleId,
            entry.PayrollItemId,
            entry.CategoryId, Notes = entry.Notes
        }, cancellationToken: ct));
    }

    public async Task<string?> PayrollItemPolicyMethodAsync(Guid payrollItemId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition("""
                SELECT method FROM payroll_item_policies
                WHERE payroll_item_id = @payrollItemId AND is_active
                  AND effective_from <= CURRENT_DATE
                  AND (effective_to IS NULL OR effective_to >= CURRENT_DATE)
                ORDER BY effective_from DESC LIMIT 1
                """, new { payrollItemId }, cancellationToken: ct));
    }

    public async Task<(int Count, decimal Amount)> OldHeldSummaryAsync(
        Guid employeeId, Guid? branchId, DateOnly before,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<(int Count, decimal Amount)>(
            new CommandDefinition("""
                SELECT COUNT(*)::int AS Count,
                       COALESCE(SUM(amount), 0) AS Amount
                FROM payroll_commission_entries
                WHERE employee_id = @employeeId
                  AND (NOT EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = @employeeId)
                       OR EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = @employeeId AND eb.branch_id = branch_id))
                  AND status IN ('held_unlisted', 'held_uncollected')
                  AND execution_date < @before
                """, new { employeeId, branchId, before }, cancellationToken: ct));
        return row;
    }

    public async Task<IReadOnlyList<PayrollCommissionEntry>> ListEntriesAsync(
        string status, Guid? branchId, int limit = 500, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCommissionEntry>(
            new CommandDefinition("""
                SELECT e.id AS Id, e.execution_line_id AS ExecutionLineId,
                       e.employee_id AS EmployeeId, emp.code AS EmployeeCode,
                       emp.name_ar AS EmployeeNameAr, e.item_id AS ItemId,
                       i.code AS ItemCode, i.name_ar AS ItemNameAr,
                       e.category_id AS CategoryId, c.name_ar AS CategoryNameAr,
                       e.booking_id AS BookingId, b.doc_no AS BookingNo,
                       e.branch_id AS BranchId, e.execution_date AS ExecutionDate,
                       e.quantity AS Quantity, e.revenue AS Revenue,
                       e.method AS Method, e.profit_percent AS ProfitPercent,
                       e.employee_percent AS EmployeePercent,
                       e.unit_value AS UnitValue,
                       e.max_percent_of_revenue AS MaxPercentOfRevenue,
                       e.max_amount AS MaxAmount,
                       e.uncapped_amount AS UncappedAmount, e.amount AS Amount,
                       e.status AS Status, e.payroll_run_id AS PayrollRunId,
                       e.notes AS Notes, e.rule_scope AS RuleScope, e.rule_id AS RuleId,
                       e.payroll_item_id AS PayrollItemId
                FROM payroll_commission_entries e
                JOIN employees emp ON emp.id = e.employee_id
                JOIN items i ON i.id = e.item_id
                LEFT JOIN item_categories c ON c.id = e.category_id
                JOIN bookings b ON b.id = e.booking_id
                WHERE (@status = 'held_old'
                       AND e.status IN ('held_unlisted', 'held_uncollected')
                       OR e.status = @status)
                  AND (@branchId::uuid IS NULL OR e.branch_id = @branchId)
                  AND (@canViewSenior OR NOT emp.is_senior_management)
                ORDER BY e.execution_date, emp.code
                LIMIT @limit
                """, new { status, branchId, limit, canViewSenior = CanViewSenior },
                cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// استبعاد يدوي صريح لمعلّقة من الشاشة (أو إلغاء الاستبعاد فتعود
    /// معلّقة لصنف غير مدرج حتى تحسمها الدورة التالية). المحتسبة لا تُمسّ.
    /// </summary>
    public async Task<bool> SetEntryExcludedAsync(Guid entryId, bool excluded,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_commission_entries
            SET status = @status, notes = @notes, payroll_run_id = NULL,
                included_at = NULL, updated_at = now()
            WHERE id = @entryId AND status <> 'included'
              AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                    WHERE se.id = payroll_commission_entries.employee_id
                      AND se.is_senior_management))
            """, new
        {
            entryId, canViewSenior = CanViewSenior,
            status = excluded ? PayrollCommissionEntryStatuses.Excluded
                              : PayrollCommissionEntryStatuses.HeldUnlisted,
            notes = excluded ? "manual" : null
        }, cancellationToken: ct));
        return rows > 0;
    }
}
