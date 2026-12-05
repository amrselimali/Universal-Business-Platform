using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قسط سلفة مستحق في فترة دورة — ما يخصمه المحرك عبر LOAN_DEDUCTION (الإصلاح 1).</summary>
public sealed record DueAdvanceInstallmentRow(Guid InstallmentId, Guid AdvanceId, Guid BranchId,
    Guid ChargeAccountId, decimal DueAmount);

/// <summary>جزاء مستحق في فترة دورة — ما يخصمه المحرك عبر PENALTY_DEDUCTION (الإصلاح 1).
/// بلا خطة: المتبقي كاملاً وInstallmentId فارغ؛ وبخطة: قسط واحد مستحق.</summary>
public sealed record DuePenaltyRow(Guid PenaltyId, Guid? SourceLineId, Guid? InstallmentId,
    Guid BranchId, Guid DebitAccountId, decimal DueAmount);

/// <summary>سلفة قائمة لموظف مع متبقّيها — للتسوية النهائية.</summary>
public sealed record OutstandingAdvanceRow(Guid AdvanceId, Guid BranchId, Guid ChargeAccountId,
    decimal RemainingAmount);

/// <summary>جزاء قائم لموظف مع متبقّيه — للتسوية النهائية.</summary>
public sealed record OutstandingPenaltyRow(Guid PenaltyId, Guid? SourceLineId, Guid BranchId,
    Guid DebitAccountId, decimal RemainingAmount);

public interface IPayrollOperationsRepository
{
    Task<IReadOnlyList<PayrollAttendanceDaily>> ListAttendanceAsync(DateOnly from, DateOnly to, Guid? employeeId = null, CancellationToken ct = default);
    Task UpsertAttendanceAsync(PayrollAttendanceDaily attendance, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollLeaveRequest>> ListLeavesAsync(DateOnly from, DateOnly to, Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateLeaveAsync(PayrollLeaveRequest leave, CancellationToken ct = default);
    Task<PayrollLeaveRequest?> GetLeaveAsync(Guid leaveId, CancellationToken ct = default);
    /// <summary>اعتماد طلب إجازة (يحوّل الحالة إلى approved) — صاحب صلاحية اعتماد الإجازات.</summary>
    Task<bool> ApproveLeaveAsync(Guid leaveId, Guid userId, CancellationToken ct = default);
    /// <summary>اعتماد يوميات الحضور في نطاق تاريخي (لا تُعدَّل بعد الاعتماد بصمت).</summary>
    Task<int> ApproveAttendanceAsync(DateOnly from, DateOnly to, Guid? employeeId, Guid userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(DateOnly from, DateOnly to, Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateAdjustmentAsync(PayrollAdjustment adjustment, CancellationToken ct = default);
    Task<IReadOnlyList<EmployeeLoan>> ListLoansAsync(Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateLoanAsync(EmployeeLoan loan, CancellationToken ct = default);
    /// <summary>أقساط سلف مستحقة في فترة (posted، غير مسواة بالكامل، superseded_at فارغ) — الإصلاح 1.
    /// عند تمرير payrollRunId تُضاف الأقساط التي استهلكتها هذه الدورة نفسها (صف تسوية
    /// origin='engine' عليها) بمبلغ الاستهلاك السابق، فيعيد حساب الدورة نفس الخصم بدل 0.
    /// الدمج نفسه يستبعد السلفة الملغاة (0256) فلا يُعاد خصمها عند إعادة حساب الدورة.</summary>
    Task<IReadOnlyList<DueAdvanceInstallmentRow>> ListDueAdvanceInstallmentsAsync(Guid employeeId,
        DateOnly from, DateOnly to, Guid? payrollRunId = null, CancellationToken ct = default);
    /// <summary>جزاءات مستحقة في فترة (بلا خطة: المتبقي كاملاً؛ وبخطة: الأقساط المستحقة) — الإصلاح 1.
    /// عند تمرير payrollRunId تُضاف الجزاءات/الأقساط التي استهلكتها هذه الدورة نفسها
    /// (صف تسوية origin='engine' عليها) بمبلغ الاستهلاك السابق.</summary>
    Task<IReadOnlyList<DuePenaltyRow>> ListDuePenaltiesAsync(Guid employeeId,
        DateOnly from, DateOnly to, Guid? payrollRunId = null, CancellationToken ct = default);
    /// <summary>السلف القائمة (المتبقي) لموظف — للتسوية النهائية.</summary>
    Task<IReadOnlyList<OutstandingAdvanceRow>> ListOutstandingAdvancesAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>الجزاءات القائمة (المتبقي) لموظف — للتسوية النهائية.</summary>
    Task<IReadOnlyList<OutstandingPenaltyRow>> ListOutstandingPenaltiesAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>تصفير/إغلاق السلف والجزاءات القائمة بتسويات بعد اعتماد تسوية نهائية — بلا حذف.</summary>
    Task<int> CloseOutstandingForFinalSettlementAsync(Guid employeeId, DateOnly settleDate,
        Guid userId, CancellationToken ct = default);
    /// <summary>تصفير القائم داخل اتصال/معاملة خارجية — ليتحد مع قيد التصفية وإنهاء
    /// الخدمة في معاملة الاعتماد الواحدة (البند 5)؛ يعيد صفوف التسوية المنشأة.</summary>
    Task<IReadOnlyList<FinalSettlementClearingRow>> CloseOutstandingForFinalSettlementAsync(
        Npgsql.NpgsqlConnection? connection, Npgsql.NpgsqlTransaction? tx, Guid employeeId,
        DateOnly settleDate, Guid userId, CancellationToken ct = default);
}

public sealed class PayrollOperationsRepository : IPayrollOperationsRepository
{
    private readonly IDbConnectionFactory _factory;
    public PayrollOperationsRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<IReadOnlyList<PayrollAttendanceDaily>> ListAttendanceAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAttendanceDaily>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, work_date AS WorkDate,
                worked_hours AS WorkedHours, overtime_hours AS OvertimeHours,
                absence_hours AS AbsenceHours, status AS Status, version AS Version
            FROM attendance_daily
            WHERE work_date BETWEEN @from AND @to AND (@employeeId IS NULL OR employee_id = @employeeId)
            ORDER BY work_date, employee_id
            """, new { from, to, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpsertAttendanceAsync(PayrollAttendanceDaily attendance, CancellationToken ct = default)
    {
        if (attendance.WorkedHours < 0 || attendance.OvertimeHours < 0 || attendance.AbsenceHours < 0)
            throw new ArgumentOutOfRangeException(nameof(attendance), "Attendance hours cannot be negative.");
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO attendance_daily
                (id, employee_id, work_date, worked_hours, overtime_hours, absence_hours, status)
            VALUES (@Id, @EmployeeId, @WorkDate, @WorkedHours, @OvertimeHours, @AbsenceHours, @Status)
            ON CONFLICT (employee_id, work_date) DO UPDATE SET
                worked_hours = EXCLUDED.worked_hours, overtime_hours = EXCLUDED.overtime_hours,
                absence_hours = EXCLUDED.absence_hours, status = EXCLUDED.status,
                version = attendance_daily.version + 1
            """, attendance, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollLeaveRequest>> ListLeavesAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollLeaveRequest>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, leave_type_code AS LeaveTypeCode,
                from_date AS FromDate, to_date AS ToDate, days AS Days, status AS Status
            FROM leave_requests
            WHERE to_date >= @from AND from_date <= @to
              AND (@employeeId IS NULL OR employee_id = @employeeId)
            ORDER BY from_date, employee_id
            """, new { from, to, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateLeaveAsync(PayrollLeaveRequest leave, CancellationToken ct = default)
    {
        if (leave.ToDate < leave.FromDate || leave.Days < 0 || string.IsNullOrWhiteSpace(leave.LeaveTypeCode))
            throw new ArgumentException("Leave type and a valid non-negative date range are required.", nameof(leave));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO leave_requests
                (id, employee_id, leave_type_code, from_date, to_date, days, status)
            VALUES (@Id, @EmployeeId, @LeaveTypeCode, @FromDate, @ToDate, @Days, @Status)
            RETURNING id
            """, leave, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAdjustment>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, payroll_item_id AS PayrollItemId,
                amount AS Amount, effective_date AS EffectiveDate, is_taxable AS IsTaxable,
                is_insurable AS IsInsurable, status AS Status
            FROM payroll_adjustments
            WHERE effective_date BETWEEN @from AND @to
              AND (@employeeId IS NULL OR employee_id = @employeeId)
            ORDER BY effective_date, employee_id
            """, new { from, to, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateAdjustmentAsync(PayrollAdjustment adjustment, CancellationToken ct = default)
    {
        if (adjustment.Amount == 0) throw new ArgumentOutOfRangeException(nameof(adjustment.Amount));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_adjustments
                (id, employee_id, payroll_item_id, amount, effective_date, is_taxable, is_insurable, status)
            VALUES (@Id, @EmployeeId, @PayrollItemId, @Amount, @EffectiveDate,
                @IsTaxable, @IsInsurable, @Status)
            RETURNING id
            """, adjustment, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<EmployeeLoan>> ListLoansAsync(Guid? employeeId = null, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<EmployeeLoan>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, principal AS Principal,
                outstanding_balance AS OutstandingBalance, installments AS Installments, status AS Status
            FROM employee_loans
            WHERE (@employeeId IS NULL OR employee_id = @employeeId)
            ORDER BY created_at DESC
            """, new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateLoanAsync(EmployeeLoan loan, CancellationToken ct = default)
    {
        if (loan.Principal <= 0 || loan.Installments <= 0)
            throw new ArgumentOutOfRangeException(nameof(loan), "Principal and installments must be positive.");
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO employee_loans
                (id, employee_id, principal, outstanding_balance, installments, status)
            VALUES (@Id, @EmployeeId, @Principal, @Principal, @Installments, @Status)
            RETURNING id
            """, loan, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<DueAdvanceInstallmentRow>> ListDueAdvanceInstallmentsAsync(
        Guid employeeId, DateOnly from, DateOnly to, Guid? payrollRunId = null,
        CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = (await connection.QueryAsync<DueAdvanceInstallmentRaw>(new CommandDefinition("""
            SELECT i.id AS InstallmentId, i.advance_id AS AdvanceId, a.branch_id AS BranchId,
                   a.charge_account_id AS ChargeAccountId, i.due_date AS DueDate, i.no AS No,
                   i.amount AS InstallmentAmount, i.paid_amount AS InstallmentPaid,
                   a.amount - COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                                        WHERE s.advance_id = a.id), 0) AS AdvanceRemaining
            FROM employee_advance_installments i
            JOIN employee_advances a ON a.id = i.advance_id
            WHERE a.employee_id = @employeeId AND a.status = 'posted'
              AND i.superseded_at IS NULL AND i.status IN ('open', 'partial')
              AND i.due_date BETWEEN @from AND @to
            ORDER BY i.due_date, i.no
            """, new { employeeId, from, to }, cancellationToken: ct))).ToList();

        // كل قسط مغطّى بمتبقّيه وبالمتبقي الكلي للسلفة (تراكمياً بترتيب الاستحقاق).
        var due = new List<DueAdvanceInstallmentRow>();
        foreach (var group in rows.GroupBy(x => x.AdvanceId))
        {
            var budget = group.First().AdvanceRemaining;
            foreach (var row in group.OrderBy(x => x.DueDate).ThenBy(x => x.No))
            {
                var take = Math.Min(row.InstallmentAmount - row.InstallmentPaid, budget);
                if (take <= 0) continue;
                budget -= take;
                due.Add(new DueAdvanceInstallmentRow(row.InstallmentId, row.AdvanceId,
                    row.BranchId, row.ChargeAccountId, take));
            }
        }

        // إعادة حساب دورة محسوبة: القسط المستهلك فيها صار paid فتستثنيه القائمة أعلاه
        // فيرجع الخصم 0 — فيُضاف مبلغ استهلاك هذه الدورة نفسها (صف origin='engine'
        // عليها)، مدموجاً في صف القسط نفسه متجاوزاً سقف المتبقي (القسط مدفوع ومتبقّيه
        // صفر)، فيعيد حساب الدورة نفس الخصم (upsert بنفس المبلغ وفرق صفر). بلا حذف.
        if (payrollRunId is { } runId)
            await MergeRunConsumedAdvanceInstallmentsAsync(connection, runId, employeeId, due, ct);
        return due;
    }

    /// <summary>يدمج مبالغ استهلاك هذه الدورة نفسها (origin='engine') في قائمة المستحق:
    /// قسط ظهر في القائمتين يُجمع مبلغاه في صف واحد (المتبقي + المستهلك سابقاً = المستحق
    /// الأصلي)، وقسط مستهلك بالكامل يُضاف بمبلغ استهلاكه وحده.</summary>
    private static async Task MergeRunConsumedAdvanceInstallmentsAsync(Npgsql.NpgsqlConnection connection,
        Guid runId, Guid employeeId, List<DueAdvanceInstallmentRow> due, CancellationToken ct)
    {
        var consumed = await connection.QueryAsync<DueAdvanceConsumedRaw>(new CommandDefinition("""
            SELECT s.installment_id AS InstallmentId, s.advance_id AS AdvanceId,
                   s.branch_id AS BranchId, s.credit_account_id AS ChargeAccountId,
                   s.amount AS DueAmount
            FROM employee_advance_settlements s
            WHERE s.payroll_run_id = @runId AND s.origin = 'engine'
              AND s.employee_id = @employeeId AND s.installment_id IS NOT NULL
              AND EXISTS (SELECT 1 FROM employee_advances a
                          WHERE a.id = s.advance_id AND a.status = 'posted')
            """, new { runId, employeeId }, cancellationToken: ct));
        var byInstallment = due.ToDictionary(x => x.InstallmentId);
        foreach (var row in consumed)
        {
            if (byInstallment.TryGetValue(row.InstallmentId, out var existing))
            {
                var index = due.IndexOf(existing);
                var merged = existing with { DueAmount = existing.DueAmount + row.DueAmount };
                due[index] = merged;
                byInstallment[row.InstallmentId] = merged;
            }
            else
            {
                var added = new DueAdvanceInstallmentRow(row.InstallmentId, row.AdvanceId,
                    row.BranchId, row.ChargeAccountId, row.DueAmount);
                due.Add(added);
                byInstallment.Add(row.InstallmentId, added);
            }
        }
    }

    public async Task<IReadOnlyList<DuePenaltyRow>> ListDuePenaltiesAsync(Guid employeeId,
        DateOnly from, DateOnly to, Guid? payrollRunId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);

        // بخطة تقسيط: الأقساط المستحقة في الفترة فقط.
        var installments = (await connection.QueryAsync<DuePenaltyInstallmentRaw>(
            new CommandDefinition("""
                SELECT i.id AS InstallmentId, i.penalty_id AS PenaltyId,
                       p.source_line_id AS SourceLineId, p.branch_id AS BranchId,
                       p.debit_account_id AS DebitAccountId,
                       i.due_date AS DueDate, i.no AS No,
                       i.amount AS InstallmentAmount, i.paid_amount AS InstallmentPaid,
                       p.amount - COALESCE((SELECT SUM(s.amount)
                                            FROM employee_advance_settlements s
                                            WHERE s.source_line_id = p.source_line_id), 0)
                           AS PenaltyRemaining
                FROM employee_penalty_installments i
                JOIN employee_penalties p ON p.id = i.penalty_id
                WHERE p.employee_id = @employeeId AND p.doc_date <= @to
                  AND p.source_line_id IS NOT NULL
                  AND i.superseded_at IS NULL AND i.status IN ('open', 'partial')
                  AND i.due_date BETWEEN @from AND @to
                ORDER BY i.due_date, i.no
                """, new { employeeId, from, to }, cancellationToken: ct))).ToList();

        // بلا خطة تقسيط: المتبقي كاملاً مرة واحدة.
        var noPlan = (await connection.QueryAsync<DuePenaltyRaw>(new CommandDefinition("""
            SELECT p.id AS PenaltyId, p.source_line_id AS SourceLineId,
                   p.branch_id AS BranchId, p.debit_account_id AS DebitAccountId,
                   p.amount - COALESCE((SELECT SUM(s.amount)
                                        FROM employee_advance_settlements s
                                        WHERE s.source_line_id = p.source_line_id), 0)
                       AS PenaltyRemaining
            FROM employee_penalties p
            WHERE p.employee_id = @employeeId AND p.doc_date <= @to
              AND p.source_line_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM employee_penalty_installments i
                              WHERE i.penalty_id = p.id AND i.superseded_at IS NULL)
            """, new { employeeId, to }, cancellationToken: ct))).ToList();

        var due = new List<DuePenaltyRow>();
        foreach (var group in installments.GroupBy(x => x.PenaltyId))
        {
            var budget = group.First().PenaltyRemaining;
            foreach (var row in group.OrderBy(x => x.DueDate).ThenBy(x => x.No))
            {
                var take = Math.Min(row.InstallmentAmount - row.InstallmentPaid, budget);
                if (take <= 0) continue;
                budget -= take;
                due.Add(new DuePenaltyRow(row.PenaltyId, row.SourceLineId, row.InstallmentId,
                    row.BranchId, row.DebitAccountId, take));
            }
        }
        foreach (var row in noPlan.Where(x => x.PenaltyRemaining > 0))
            due.Add(new DuePenaltyRow(row.PenaltyId, row.SourceLineId, null,
                row.BranchId, row.DebitAccountId, row.PenaltyRemaining));

        // إعادة حساب دورة محسوبة — نفس منطق الأقساط أعلاه: الجزاء/القسط المستهلك فيها
        // صار مسوّى فتستثنيه القائمة أعلاه فيرجع الخصم 0 — فيُضاف مبلغ استهلاك هذه
        // الدورة نفسها (صف origin='engine' عليها)، مدموجاً في صف الجزاء نفسه. بلا حذف.
        if (payrollRunId is { } penaltyRunId)
            await MergeRunConsumedPenaltiesAsync(connection, penaltyRunId, employeeId, due, ct);
        return due;
    }

    /// <summary>يدمج مبالغ استهلاك هذه الدورة نفسها (origin='engine') في قائمة الجزاءات
    /// المستحقة: المفتاح (InstallmentId للقسط، أو SourceLineId للجزاء بلا خطة)؛
    /// جزاء ظهر في القائمتين يُجمع مبلغاه في صف واحد.</summary>
    private static async Task MergeRunConsumedPenaltiesAsync(Npgsql.NpgsqlConnection connection,
        Guid runId, Guid employeeId, List<DuePenaltyRow> due, CancellationToken ct)
    {
        var consumed = await connection.QueryAsync<DuePenaltyRaw>(new CommandDefinition("""
            SELECT p.id AS PenaltyId, s.source_line_id AS SourceLineId,
                   s.installment_id AS InstallmentId, s.branch_id AS BranchId,
                   s.credit_account_id AS DebitAccountId, s.amount AS PenaltyRemaining
            FROM employee_advance_settlements s
            JOIN employee_penalties p ON p.source_line_id = s.source_line_id
            WHERE s.payroll_run_id = @runId AND s.origin = 'engine'
              AND s.employee_id = @employeeId AND s.source_line_id IS NOT NULL
            """, new { runId, employeeId }, cancellationToken: ct));
        var byKey = due.ToDictionary(x => (x.InstallmentId, x.SourceLineId));
        foreach (var row in consumed)
        {
            var key = (row.InstallmentId, row.SourceLineId);
            if (byKey.TryGetValue(key, out var existing))
            {
                var index = due.IndexOf(existing);
                var merged = existing with { DueAmount = existing.DueAmount + row.PenaltyRemaining };
                due[index] = merged;
                byKey[key] = merged;
            }
            else
            {
                var added = new DuePenaltyRow(row.PenaltyId, row.SourceLineId, row.InstallmentId,
                    row.BranchId, row.DebitAccountId, row.PenaltyRemaining);
                due.Add(added);
                byKey.Add(key, added);
            }
        }
    }

    public async Task<IReadOnlyList<OutstandingAdvanceRow>> ListOutstandingAdvancesAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await QueryOutstandingAdvancesAsync(connection, null, employeeId, ct);
    }

    public async Task<IReadOnlyList<OutstandingPenaltyRow>> ListOutstandingPenaltiesAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await QueryOutstandingPenaltiesAsync(connection, null, employeeId, ct);
    }

    /// <summary>
    /// بعد اعتماد تسوية نهائية: تُصفَّر السلف والجزاءات القائمة بصفوف تسوية (method='payroll'،
    /// بلا قيد الآن — قيدها وظيفة لاحقة)، والجزاء المقسّط تُغلق أقساطه معه. بلا حذف.
    /// </summary>
    public async Task<int> CloseOutstandingForFinalSettlementAsync(Guid employeeId,
        DateOnly settleDate, Guid userId, CancellationToken ct = default)
    {
        var rows = await CloseOutstandingForFinalSettlementAsync(null, null, employeeId,
            settleDate, userId, ct);
        return rows.Count;
    }

    /// <summary>
    /// تصفير القائم داخل اتصال/معاملة خارجية — ليتحد مع قيد التصفية وإنهاء الخدمة
    /// في معاملة الاعتماد الواحدة (البند 5). يعيد صفوف التسوية المنشأة (بفرع كل صف
    /// وحسابه الدائن ومبلغه) ليرحّل قيد تصفيتها في نفس المعاملة بدل
    /// <c>journal_entry_id = NULL</c>؛ الجزاء بلا <c>source_line_id</c> يُترك كما هو.
    /// هذا التخطي للصفوف القديمة فقط (قبل ميجريشن 0257): الجزاء الجديد بلا سطر
    /// مصدر مرفوض عند الإنشاء بتريجر قاعدة البيانات
    /// <c>trg_employee_penalty_require_source_line</c>، فلا ينشأ صف جديد بلا
    /// سطر؛ والصفوف القديمة NULL تُراجَع عبر سكربت الفحص الحي (لا تُخترَع لها سطور).
    /// </summary>
    public async Task<IReadOnlyList<FinalSettlementClearingRow>>
        CloseOutstandingForFinalSettlementAsync(Npgsql.NpgsqlConnection? connection,
            Npgsql.NpgsqlTransaction? tx, Guid employeeId, DateOnly settleDate, Guid userId,
            CancellationToken ct = default)
    {
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            var ownsTx = tx is null;
            tx ??= await connection.BeginTransactionAsync(ct);
            try
            {
                var created = await CloseOutstandingCoreAsync(connection, tx, employeeId,
                    settleDate, userId, ct);
                if (ownsTx) await tx.CommitAsync(ct);
                return created;
            }
            catch
            {
                if (ownsTx) await tx.RollbackAsync(ct);
                throw;
            }
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }

    private async Task<IReadOnlyList<FinalSettlementClearingRow>> CloseOutstandingCoreAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction tx, Guid employeeId,
        DateOnly settleDate, Guid userId, CancellationToken ct)
    {
        var advances = await QueryOutstandingAdvancesAsync(connection, tx, employeeId, ct);
        var penalties = await QueryOutstandingPenaltiesAsync(connection, tx, employeeId, ct);
        if (advances.Count == 0 && penalties.Count == 0)
            return Array.Empty<FinalSettlementClearingRow>();

        // الحساب المقابل (المدين عند ترحيل القيد لاحقاً): خصومات المرتب المستحقة ثم المستحق العام.
        var offsetAccount = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults
            WHERE account_id IS NOT NULL
              AND setting_key IN ('payroll_deductions_payable', 'payroll_payable')
            ORDER BY CASE setting_key WHEN 'payroll_deductions_payable' THEN 0 ELSE 1 END
            LIMIT 1
            """, transaction: tx, cancellationToken: ct));
        if (offsetAccount is null || offsetAccount == Guid.Empty)
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.PayrollDeductionsPayable, ["module"] = "payroll"
                });

        var created = new List<FinalSettlementClearingRow>();
        foreach (var advance in advances)
        {
            var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                            @date::date, 'ADS'::varchar, 6::smallint)
                """, new { branchId = advance.BranchId, date = settleDate }, tx,
                cancellationToken: ct));
            var rowId = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_advance_settlements
                    (id, doc_no, branch_id, employee_id, advance_id, source_line_id,
                     installment_id, settle_date, amount, method, treasury_id,
                     offset_account_id, credit_account_id, payroll_run_id, payroll_item_id,
                     journal_entry_id, notes, created_by, origin)
                VALUES (@id, @docNo, @branchId, @employeeId, @advanceId, NULL, NULL,
                        @date, @amount, 'payroll', NULL, @offset, @credit,
                        NULL, NULL, NULL, @notes, @userId, 'engine')
                """, new
            {
                id = rowId, docNo, branchId = advance.BranchId,
                employeeId, advanceId = advance.AdvanceId, date = settleDate,
                amount = advance.RemainingAmount, offset = offsetAccount.Value,
                credit = advance.ChargeAccountId, notes = "تسوية نهائية لنهاية الخدمة",
                userId
            }, tx, cancellationToken: ct));
            created.Add(new FinalSettlementClearingRow(rowId, advance.BranchId,
                advance.RemainingAmount, advance.ChargeAccountId, settleDate.ToDateTime(TimeOnly.MinValue), docNo));
        }

        foreach (var penalty in penalties)
        {
            // جزاء بلا سطر قيد لا يمكن تصفيره بتسوية (المتبقي يُحسب على source_line_id) —
            // يُترك كما هو؛ وهذا للصفوف القديمة فقط: الجزاء الجديد بلا سطر مرفوض
            // عند الإنشاء بتريجر 0257، والقديم NULL يُراجَع عبر سكربت الفحص الحي.
            if (penalty.SourceLineId is null) continue;
            var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                SELECT next_document_number('EMP_ADV_SETTLE'::varchar, @branchId::uuid,
                                            @date::date, 'ADS'::varchar, 6::smallint)
                """, new { branchId = penalty.BranchId, date = settleDate }, tx,
                cancellationToken: ct));
            var rowId = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_advance_settlements
                    (id, doc_no, branch_id, employee_id, advance_id, source_line_id,
                     installment_id, settle_date, amount, method, treasury_id,
                     offset_account_id, credit_account_id, payroll_run_id, payroll_item_id,
                     journal_entry_id, notes, created_by, origin)
                VALUES (@id, @docNo, @branchId, @employeeId, NULL, @sourceLineId, NULL,
                        @date, @amount, 'payroll', NULL, @offset, @credit,
                        NULL, NULL, NULL, @notes, @userId, 'engine')
                """, new
            {
                id = rowId, docNo, branchId = penalty.BranchId,
                employeeId, sourceLineId = penalty.SourceLineId.Value, date = settleDate,
                amount = penalty.RemainingAmount, offset = offsetAccount.Value,
                credit = penalty.DebitAccountId, notes = "تسوية نهائية لنهاية الخدمة",
                userId
            }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_penalty_installments
                SET paid_amount = amount, status = 'paid'
                WHERE penalty_id = @penaltyId AND superseded_at IS NULL AND status <> 'paid'
                """, new { penaltyId = penalty.PenaltyId }, tx, cancellationToken: ct));
            created.Add(new FinalSettlementClearingRow(rowId, penalty.BranchId,
                penalty.RemainingAmount, penalty.DebitAccountId, settleDate.ToDateTime(TimeOnly.MinValue), docNo));
        }

        return created;
    }

    private static async Task<IReadOnlyList<OutstandingAdvanceRow>> QueryOutstandingAdvancesAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? tx, Guid employeeId,
        CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<OutstandingAdvanceRow>(new CommandDefinition("""
            SELECT a.id AS AdvanceId, a.branch_id AS BranchId,
                   a.charge_account_id AS ChargeAccountId,
                   a.amount - COALESCE((SELECT SUM(s.amount)
                                        FROM employee_advance_settlements s
                                        WHERE s.advance_id = a.id), 0) AS RemainingAmount
            FROM employee_advances a
            WHERE a.employee_id = @employeeId AND a.status = 'posted'
            """, new { employeeId }, tx, cancellationToken: ct))).ToList();
        return rows.Where(x => x.RemainingAmount > 0).ToList();
    }

    private static async Task<IReadOnlyList<OutstandingPenaltyRow>> QueryOutstandingPenaltiesAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? tx, Guid employeeId,
        CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<OutstandingPenaltyRow>(new CommandDefinition("""
            SELECT p.id AS PenaltyId, p.source_line_id AS SourceLineId,
                   p.branch_id AS BranchId, p.debit_account_id AS DebitAccountId,
                   p.amount - COALESCE((SELECT SUM(s.amount)
                                        FROM employee_advance_settlements s
                                        WHERE s.source_line_id = p.source_line_id), 0)
                       AS RemainingAmount
            FROM employee_penalties p
            WHERE p.employee_id = @employeeId
            """, new { employeeId }, tx, cancellationToken: ct))).ToList();
        return rows.Where(x => x.RemainingAmount > 0).ToList();
    }

    private sealed class DueAdvanceConsumedRaw
    {
        public Guid InstallmentId { get; set; }
        public Guid AdvanceId { get; set; }
        public Guid BranchId { get; set; }
        public Guid ChargeAccountId { get; set; }
        public decimal DueAmount { get; set; }
    }

    private sealed class DueAdvanceInstallmentRaw
    {
        public Guid InstallmentId { get; set; }
        public Guid AdvanceId { get; set; }
        public Guid BranchId { get; set; }
        public Guid ChargeAccountId { get; set; }
        public DateTime DueDate { get; set; }
        public int No { get; set; }
        public decimal InstallmentAmount { get; set; }
        public decimal InstallmentPaid { get; set; }
        public decimal AdvanceRemaining { get; set; }
    }

    private sealed class DuePenaltyInstallmentRaw
    {
        public Guid InstallmentId { get; set; }
        public Guid PenaltyId { get; set; }
        public Guid? SourceLineId { get; set; }
        public Guid BranchId { get; set; }
        public Guid DebitAccountId { get; set; }
        public DateTime DueDate { get; set; }
        public int No { get; set; }
        public decimal InstallmentAmount { get; set; }
        public decimal InstallmentPaid { get; set; }
        public decimal PenaltyRemaining { get; set; }
    }

    private sealed class DuePenaltyRaw
    {
        public Guid PenaltyId { get; set; }
        public Guid? SourceLineId { get; set; }
        public Guid? InstallmentId { get; set; }
        public Guid BranchId { get; set; }
        public Guid DebitAccountId { get; set; }
        public decimal PenaltyRemaining { get; set; }
    }

    public async Task<PayrollLeaveRequest?> GetLeaveAsync(Guid leaveId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollLeaveRequest>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, leave_type_code AS LeaveTypeCode,
                   from_date AS FromDate, to_date AS ToDate, days AS Days, status AS Status
            FROM leave_requests WHERE id = @leaveId
            """, new { leaveId }, cancellationToken: ct));
    }

    public async Task<bool> ApproveLeaveAsync(Guid leaveId, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE leave_requests SET status = 'approved'
            WHERE id = @leaveId AND status <> 'approved'
            """, new { leaveId }, cancellationToken: ct)) == 1;
    }

    public async Task<int> ApproveAttendanceAsync(DateOnly from, DateOnly to, Guid? employeeId,
        Guid userId, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE attendance_daily
            SET status = 'approved', version = version + 1
            WHERE work_date BETWEEN @from AND @to
              AND status <> 'approved'
              AND (@employeeId IS NULL OR employee_id = @employeeId)
            """, new { from, to, employeeId }, cancellationToken: ct));
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new ArgumentException("The date range is invalid.");
    }
}
