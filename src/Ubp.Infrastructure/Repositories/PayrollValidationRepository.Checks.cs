using Dapper;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// استعلامات أدلة فحوصات المرحلة 3 (0288) — قراءة فقط، كلها على تنفيذ
/// مرحَّل غير معكوس وحضور يومي داخل نافذة متغيرات الدورة وفرعها.
/// </summary>
public sealed partial class PayrollValidationRepository
{
    private const string ExecutionScope = """
        FROM booking_execution_lines el
        JOIN booking_executions be ON be.id = el.execution_id
        JOIN bookings b ON b.id = be.booking_id
        JOIN employees e ON e.id = el.employee_id
        WHERE be.status = 'posted' AND NOT be.is_reversed
          AND be.execution_date BETWEEN @from AND @to
          AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
               OR e.branch_id IS NULL)
          AND (NOT @executorsOnly OR e.is_service_executor)
        """;

    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutionWithoutRevenueAsync(
        Guid? branchId, DateOnly from, DateOnly to, decimal ceiling, bool executorsOnly,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition($"""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(*)::int AS Count,
                   COALESCE(SUM(COALESCE(el.net_amount, el.total_amount, 0)), 0) AS Amount,
                   @ceiling AS Amount2,
                   array_to_string((array_agg(DISTINCT b.doc_no))[1:3], ', ') AS Sample
            {ExecutionScope}
              AND COALESCE(el.net_amount, el.total_amount, 0) <= @ceiling
            GROUP BY e.id, e.code, e.name_ar, e.name_en ORDER BY e.code LIMIT 200
            """, new { branchId, from, to, ceiling, executorsOnly },
            cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// حضور بتنفيذ أقل كثيراً من أيامه (0305): أيام الحضور فوق الحد،
    /// والتنفيذ أقل من جلسة لكل عدد أيام مضبوط — عملية واحدة لا تغطي
    /// شهر حضور. بلا قصر على النشطين: السجل نفسه هو الدليل.
    /// </summary>
    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> AttendanceWithoutExecutionAsync(
        Guid? branchId, DateOnly from, DateOnly to, int minDays,
        decimal daysPerExecution, bool executorsOnly,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition("""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(DISTINCT d.work_date)::int AS Count,
                   COALESCE(SUM(d.worked_hours), 0) AS Amount,
                   COALESCE(exe.lines, 0) AS Amount2
            FROM employees e
            JOIN attendance_daily d ON d.employee_id = e.id
                 AND d.work_date BETWEEN @from AND @to
                 AND (d.worked_hours > 0 OR d.check_in IS NOT NULL)
            LEFT JOIN LATERAL (
                SELECT COUNT(*) AS lines
                FROM booking_execution_lines el
                JOIN booking_executions be ON be.id = el.execution_id
                WHERE el.employee_id = e.id AND be.status = 'posted'
                  AND NOT be.is_reversed
                  AND be.execution_date BETWEEN @from AND @to) exe ON true
            WHERE (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            GROUP BY e.id, e.code, e.name_ar, e.name_en, exe.lines
            HAVING COUNT(DISTINCT d.work_date) >= @minDays
               AND COALESCE(exe.lines, 0) * @daysPerExecution
                   < COUNT(DISTINCT d.work_date)
            ORDER BY e.code LIMIT 200
            """, new { branchId, from, to, minDays, daysPerExecution, executorsOnly },
            cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutionWithoutAttendanceAsync(
        Guid? branchId, DateOnly from, DateOnly to, int minExecutions, int maxDays,
        bool executorsOnly, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition($"""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(*)::int AS Count,
                   COALESCE((SELECT COUNT(DISTINCT d.work_date) FROM attendance_daily d
                             WHERE d.employee_id = e.id
                               AND d.work_date BETWEEN @from AND @to
                               AND (d.worked_hours > 0 OR d.check_in IS NOT NULL)), 0)
                       AS Amount,
                   COALESCE(SUM(COALESCE(el.net_amount, el.total_amount, 0)), 0) AS Amount2
            {ExecutionScope}
            GROUP BY e.id, e.code, e.name_ar, e.name_en
            HAVING COUNT(*) >= @minExecutions
               AND COALESCE((SELECT COUNT(DISTINCT d.work_date) FROM attendance_daily d
                             WHERE d.employee_id = e.id
                               AND d.work_date BETWEEN @from AND @to
                               AND (d.worked_hours > 0 OR d.check_in IS NOT NULL)), 0)
                   <= @maxDays
            ORDER BY e.code LIMIT 200
            """, new { branchId, from, to, minExecutions, maxDays, executorsOnly },
            cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnitPriceOutOfRangeAsync(
        Guid? branchId, DateOnly from, DateOnly to, decimal? generalMin, decimal? generalMax,
        bool executorsOnly, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition($"""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(*)::int AS Count, MIN(el.unit_price) AS Amount,
                   MAX(el.unit_price) AS Amount2,
                   i.name_ar || ' [' ||
                   COALESCE(COALESCE(r.min_price, @generalMin)::text, '…') || ' - ' ||
                   COALESCE(COALESCE(r.max_price, @generalMax)::text, '…') || ']'
                       AS Sample,
                   COALESCE(i.name_en, i.name_ar) || ' [' ||
                   COALESCE(COALESCE(r.min_price, @generalMin)::text, '…') || ' - ' ||
                   COALESCE(COALESCE(r.max_price, @generalMax)::text, '…') || ']'
                       AS SampleEn
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN employees e ON e.id = el.employee_id
            JOIN items i ON i.id = el.item_id
            LEFT JOIN payroll_item_price_ranges r
                   ON r.item_id = el.item_id AND r.is_enabled
            WHERE be.status = 'posted' AND NOT be.is_reversed
              AND be.execution_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
              AND el.unit_price IS NOT NULL
              AND (COALESCE(r.min_price, @generalMin) IS NOT NULL
                   OR COALESCE(r.max_price, @generalMax) IS NOT NULL)
              AND ((COALESCE(r.min_price, @generalMin) IS NOT NULL
                    AND el.unit_price < COALESCE(r.min_price, @generalMin))
                   OR (COALESCE(r.max_price, @generalMax) IS NOT NULL
                    AND el.unit_price > COALESCE(r.max_price, @generalMax)))
            GROUP BY e.id, e.code, e.name_ar, e.name_en, i.code, i.name_ar, i.name_en,
                     r.min_price, r.max_price
            ORDER BY e.code, i.code LIMIT 200
            """, new { branchId, from, to, generalMin, generalMax, executorsOnly },
            cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> SuspectDeductionsAsync(
        Guid runId, decimal percentOfGross, decimal amountLimit,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition("""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   1 AS Count, r.deductions_amount AS Amount, r.gross_amount AS Amount2,
                   (SELECT string_agg(x.label, '؛ ') FROM (
                        SELECT pi.name_ar || ' ' || ABS(d.amount)::text AS label
                        FROM payroll_result_details d
                        JOIN payroll_items pi ON pi.code = d.item_code
                        WHERE d.payroll_result_id = r.id
                          AND pi.category_code = 'deduction' AND d.amount <> 0
                        ORDER BY ABS(d.amount) DESC LIMIT 5) x) AS Sample,
                   (SELECT string_agg(x.label, '; ') FROM (
                        SELECT COALESCE(pi.name_en, pi.name_ar) || ' ' ||
                               ABS(d.amount)::text AS label
                        FROM payroll_result_details d
                        JOIN payroll_items pi ON pi.code = d.item_code
                        WHERE d.payroll_result_id = r.id
                          AND pi.category_code = 'deduction' AND d.amount <> 0
                        ORDER BY ABS(d.amount) DESC LIMIT 5) x) AS SampleEn
            FROM payroll_results r
            JOIN employees e ON e.id = r.employee_id
            WHERE r.payroll_run_id = @runId AND r.deductions_amount > 0
              AND ((@percentOfGross > 0 AND r.gross_amount > 0
                    AND r.deductions_amount > r.gross_amount * @percentOfGross / 100)
                   OR (@amountLimit > 0 AND r.deductions_amount > @amountLimit))
            ORDER BY e.code LIMIT 200
            """, new { runId, percentOfGross, amountLimit },
            cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> IncompletePunchesAsync(
        Guid? branchId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition("""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(*)::int AS Count, 0 AS Amount,
                   array_to_string((array_agg(to_char(d.work_date, 'DD/MM/YYYY') ORDER BY d.work_date))[1:3],
                       ', ') AS Sample
            FROM attendance_daily d
            JOIN employees e ON e.id = d.employee_id
            WHERE d.work_date BETWEEN @from AND @to
              AND (((d.check_in IS NULL) <> (d.check_out IS NULL))
                   OR (d.check_in IS NULL AND d.check_out IS NULL
                       AND COALESCE(d.worked_hours, 0) = 0
                       AND COALESCE(d.absence_hours, 0) = 0
                       AND COALESCE(d.overtime_hours, 0) = 0
                       AND COALESCE(d.late_hours, 0) = 0))
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
            GROUP BY e.id, e.code, e.name_ar, e.name_en ORDER BY e.code LIMIT 200
            """, new { branchId, from, to }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> HeldCommissionsAsync(
        Guid? branchId, DateOnly to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition("""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   COUNT(*)::int AS Count, COALESCE(SUM(c.amount), 0) AS Amount,
                   string_agg(DISTINCT CASE c.status
                       WHEN 'held_unlisted' THEN 'صنف بلا قاعدة عمولة'
                       ELSE 'إيراد غير محصّل' END, '، ') AS Sample,
                   string_agg(DISTINCT CASE c.status
                       WHEN 'held_unlisted' THEN 'item with no commission rule'
                       ELSE 'uncollected revenue' END, ', ') AS SampleEn
            FROM payroll_commission_entries c
            JOIN employees e ON e.id = c.employee_id
            WHERE c.status IN ('held_unlisted', 'held_uncollected')
              AND c.execution_date <= @to
              AND (@branchId::uuid IS NULL OR c.branch_id = @branchId)
            GROUP BY e.id, e.code, e.name_ar, e.name_en ORDER BY e.code LIMIT 200
            """, new { branchId, to }, cancellationToken: ct))).ToList();
    }

    /// <summary>بيانات ناقصة: موظف نشط بالفرع بلا ملف مرتبات أو بلا أي بند مفعَّل.</summary>
    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>> MissingEmployeeDataAsync(
        Guid? branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(new CommandDefinition("""
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   1 AS Count, 0 AS Amount,
                   CASE WHEN p.employee_id IS NULL THEN 'no_profile'
                        ELSE 'no_active_items' END AS Sample
            FROM employees e
            LEFT JOIN payroll_employee_profiles p ON p.employee_id = e.id
            WHERE e.is_active
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId)
              AND (p.employee_id IS NULL
                   OR NOT EXISTS (SELECT 1 FROM payroll_employee_items ei
                                  WHERE ei.employee_id = e.id AND ei.is_active))
            ORDER BY e.code LIMIT 200
            """, new { branchId }, cancellationToken: ct))).ToList();
    }
}
