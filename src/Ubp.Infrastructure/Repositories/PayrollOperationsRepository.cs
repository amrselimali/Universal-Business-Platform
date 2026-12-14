using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;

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
    Task<IReadOnlyList<PayrollLeaveType>> ListLeaveTypesAsync(CancellationToken ct = default);
    Task UpsertLeaveTypeAsync(PayrollLeaveType type, CancellationToken ct = default);
    Task<PayrollLeaveRequest?> GetLeaveAsync(Guid leaveId, CancellationToken ct = default);
    /// <summary>اعتماد طلب إجازة (يحوّل الحالة إلى approved) — صاحب صلاحية اعتماد الإجازات.</summary>
    Task<bool> ApproveLeaveAsync(Guid leaveId, Guid userId, CancellationToken ct = default);
    /// <summary>اعتماد يوميات الحضور في نطاق تاريخي (لا تُعدَّل بعد الاعتماد بصمت).</summary>
    Task<int> ApproveAttendanceAsync(DateOnly from, DateOnly to, Guid? employeeId, Guid userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(DateOnly from, DateOnly to, Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateAdjustmentAsync(PayrollAdjustment adjustment, CancellationToken ct = default);
    Task<bool> ApproveAdjustmentAsync(Guid id, CancellationToken ct = default);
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

public sealed partial class PayrollOperationsRepository : IPayrollOperationsRepository, IPayrollAttendanceQueries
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
                absence_hours AS AbsenceHours,
                weekend_overtime_hours AS WeekendOvertimeHours,
                weekend_overtime_multiplier AS WeekendOvertimeMultiplier,
                check_in AS CheckIn, check_out AS CheckOut,
                status AS Status, version AS Version
            FROM attendance_daily
            WHERE work_date BETWEEN @from AND @to AND (@employeeId IS NULL OR employee_id = @employeeId)
            ORDER BY work_date, employee_id
            """, new { from, to, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpsertAttendanceAsync(PayrollAttendanceDaily attendance, CancellationToken ct = default)
    {
        if (attendance.WorkedHours < 0 || attendance.OvertimeHours < 0 || attendance.AbsenceHours < 0
            || attendance.WeekendOvertimeHours < 0)
            throw new ArgumentOutOfRangeException(nameof(attendance), "Attendance hours cannot be negative.");
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO attendance_daily
                (id, employee_id, work_date, worked_hours, overtime_hours, absence_hours,
                 weekend_overtime_hours, weekend_overtime_multiplier, check_in, check_out, status)
            VALUES (@Id, @EmployeeId, @WorkDate, @WorkedHours, @OvertimeHours, @AbsenceHours,
                    @WeekendOvertimeHours, @WeekendOvertimeMultiplier, @CheckIn, @CheckOut, @Status)
            ON CONFLICT (employee_id, work_date) DO UPDATE SET
                worked_hours = EXCLUDED.worked_hours, overtime_hours = EXCLUDED.overtime_hours,
                absence_hours = EXCLUDED.absence_hours,
                weekend_overtime_hours = EXCLUDED.weekend_overtime_hours,
                weekend_overtime_multiplier = EXCLUDED.weekend_overtime_multiplier,
                check_in = EXCLUDED.check_in, check_out = EXCLUDED.check_out,
                status = EXCLUDED.status,
                version = attendance_daily.version + 1
            """, attendance, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollLeaveRequest>> ListLeavesAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollLeaveRequest>(new CommandDefinition("""
            SELECT lr.id AS Id, lr.employee_id AS EmployeeId, lr.leave_type_code AS LeaveTypeCode,
                lr.from_date AS FromDate, lr.to_date AS ToDate, lr.days AS Days, lr.status AS Status,
                COALESCE(lt.is_paid, true) AS IsPaid
            FROM leave_requests lr
            LEFT JOIN leave_types lt ON lower(lt.code) = lower(lr.leave_type_code) AND lt.is_active
            WHERE lr.to_date >= @from AND lr.from_date <= @to
              AND (@employeeId IS NULL OR lr.employee_id = @employeeId)
            ORDER BY lr.from_date, lr.employee_id
            """, new { from, to, employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollLeaveType>> ListLeaveTypesAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollLeaveType>(new CommandDefinition("""
            SELECT code AS Code, name AS Name, is_paid AS IsPaid, is_active AS IsActive
            FROM leave_types ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpsertLeaveTypeAsync(PayrollLeaveType type, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(type.Code))
            throw new ArgumentException("Leave type code is required.", nameof(type));
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO leave_types (code, name, is_paid, is_active)
            VALUES (@Code, @Name, @IsPaid, @IsActive)
            ON CONFLICT (code) DO UPDATE SET name = EXCLUDED.name,
                is_paid = EXCLUDED.is_paid, is_active = EXCLUDED.is_active, updated_at = now()
            """, type, cancellationToken: ct));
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

    public async Task<bool> ApproveAdjustmentAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE payroll_adjustments SET status = 'approved' WHERE id = @id AND lower(status) = 'draft'",
            new { id }, cancellationToken: ct)) > 0;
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
}
