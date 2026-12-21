using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// جزء أنواع صرف الموظف ومصروفاته (أجر الجلسة) من PayrollCommissionRepository
/// (0287): الصرف قيد فوري مدين حساب نوع الصرف / دائن حساب الخزينة، بلا أي
/// صف سلفة أو خصم مرتب — أجر الجلسة مصروف لا يُسترد من الموظف.
/// </summary>
public sealed partial class PayrollCommissionRepository
{
    public async Task<IReadOnlyList<PayrollEmployeeExpenseType>> ListExpenseTypesAsync(
        bool activeOnly, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollEmployeeExpenseType>(
            new CommandDefinition("""
                SELECT t.id AS Id, t.code AS Code, t.name_ar AS NameAr,
                       t.name_en AS NameEn, t.account_id AS AccountId,
                       a.name_ar AS AccountName, t.is_session_fee AS IsSessionFee,
                       t.is_active AS IsActive
                FROM payroll_employee_expense_types t
                JOIN accounts a ON a.id = t.account_id
                WHERE (NOT @activeOnly OR t.is_active)
                ORDER BY t.code
                """, new { activeOnly }, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveExpenseTypeAsync(PayrollEmployeeExpenseType type,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        if (type.Id == Guid.Empty)
        {
            var id = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_employee_expense_types
                    (id, code, name_ar, name_en, account_id, is_session_fee,
                     is_active, created_by, updated_by, updated_at)
                VALUES (@id, @Code, @NameAr, @NameEn, @AccountId, @IsSessionFee,
                        @IsActive, @userId, @userId, now())
                """, new
            {
                id, type.Code, type.NameAr, type.NameEn, type.AccountId,
                type.IsSessionFee, type.IsActive, userId
            }, cancellationToken: ct));
            return id;
        }
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_employee_expense_types SET
                code = @Code, name_ar = @NameAr, name_en = @NameEn,
                account_id = @AccountId, is_session_fee = @IsSessionFee,
                is_active = @IsActive, updated_by = @userId, updated_at = now()
            WHERE id = @Id
            """, new
        {
            type.Id, type.Code, type.NameAr, type.NameEn, type.AccountId,
            type.IsSessionFee, type.IsActive, userId
        }, cancellationToken: ct));
        return type.Id;
    }

    public async Task<PayrollEmployeeExpense> CreateEmployeeExpenseAsync(
        PayrollEmployeeExpenseInput input, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var type = await connection.QuerySingleOrDefaultAsync<PayrollEmployeeExpenseType>(
            new CommandDefinition("""
                SELECT id AS Id, code AS Code, name_ar AS NameAr,
                       account_id AS AccountId, is_session_fee AS IsSessionFee,
                       is_active AS IsActive
                FROM payroll_employee_expense_types WHERE id = @id
                """, new { id = input.ExpenseTypeId }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.not_found");
        if (!type.IsActive)
            throw new ValidationAppException("validation.payroll_expense_type_inactive");
        var treasuryAccount = await connection.ExecuteScalarAsync<Guid?>(
            new CommandDefinition("""
                SELECT account_id FROM treasuries
                WHERE id = @id AND branch_id = @branchId AND is_active
                """, new { id = input.TreasuryId, branchId = input.BranchId }, tx,
                cancellationToken: ct))
            ?? throw new ValidationAppException("validation.not_found");

        var id = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMPLOYEE_EXPENSE'::varchar, @branchId::uuid,
                                        @docDate::date, 'EE'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, docDate = input.DocDate }, tx,
            cancellationToken: ct));
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'cash' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        var description = $"{type.NameAr} {docNo}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @docDate, @docNo, @description,
                    'draft', 'employee_expense', @id, @amount, @amount, @userId)
            """, new
        {
            entryId, journalId, branchId = input.BranchId, docDate = input.DocDate,
            docNo, description, id, amount = input.Amount, userId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debit, @description, @amount, 0, @branchId, @docDate),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @docDate)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
            debit = type.AccountId, credit = treasuryAccount, description,
            amount = input.Amount, branchId = input.BranchId, docDate = input.DocDate
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_employee_expenses
                (id, branch_id, doc_no, doc_date, employee_id, expense_type_id,
                 treasury_id, treasury_method_id, sessions_count, unit_amount,
                 amount, status, journal_entry_id, notes, created_by, posted_at)
            VALUES (@id, @BranchId, @docNo, @DocDate, @EmployeeId, @ExpenseTypeId,
                    @TreasuryId, @TreasuryMethodId, @SessionsCount, @UnitAmount,
                    @Amount, 'posted', @entryId, @Notes, @userId, now())
            """, new
        {
            id, input.BranchId, docNo, input.DocDate, input.EmployeeId,
            input.ExpenseTypeId, input.TreasuryId, input.TreasuryMethodId,
            input.SessionsCount, input.UnitAmount, input.Amount, entryId,
            input.Notes, userId
        }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return (await ListEmployeeExpensesAsync(input.BranchId, input.EmployeeId,
            input.DocDate, input.DocDate, 200, ct)).First(x => x.Id == id);
    }

    public async Task<IReadOnlyList<PayrollEmployeeExpense>> ListEmployeeExpensesAsync(
        Guid? branchId, Guid? employeeId, DateOnly? from, DateOnly? to,
        int limit = 200, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollEmployeeExpense>(
            new CommandDefinition("""
                SELECT x.id AS Id, x.branch_id AS BranchId, x.doc_no AS DocNo,
                       x.doc_date AS DocDate, x.employee_id AS EmployeeId,
                       e.name_ar AS EmployeeNameAr, x.expense_type_id AS ExpenseTypeId,
                       t.name_ar AS ExpenseTypeNameAr,
                       t.is_session_fee AS IsSessionFee, x.treasury_id AS TreasuryId,
                       tr.name_ar AS TreasuryNameAr,
                       x.treasury_method_id AS TreasuryMethodId,
                       x.sessions_count AS SessionsCount,
                       x.unit_amount AS UnitAmount, x.amount AS Amount,
                       x.status AS Status, x.journal_entry_id AS JournalEntryId,
                       x.notes AS Notes
                FROM payroll_employee_expenses x
                JOIN employees e ON e.id = x.employee_id
                JOIN payroll_employee_expense_types t ON t.id = x.expense_type_id
                JOIN treasuries tr ON tr.id = x.treasury_id
                WHERE (@branchId::uuid IS NULL OR x.branch_id = @branchId)
                  AND (@employeeId::uuid IS NULL OR x.employee_id = @employeeId)
                  AND (@from::date IS NULL OR x.doc_date >= @from)
                  AND (@to::date IS NULL OR x.doc_date <= @to)
                  AND (@canViewSenior OR NOT e.is_senior_management)
                ORDER BY x.doc_date DESC, x.created_at DESC
                LIMIT @limit
                """, new { branchId, employeeId, from, to, limit, canViewSenior = CanViewSenior },
                cancellationToken: ct))).ToList();
    }

    /// <summary>مجموع أجر الجلسة المرحَّل لموظف في فترة — لحارس الازدواج مع المرتب.</summary>
    public async Task<decimal> SessionFeeTotalAsync(Guid employeeId, DateOnly from,
        DateOnly to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(x.amount), 0)
            FROM payroll_employee_expenses x
            JOIN payroll_employee_expense_types t ON t.id = x.expense_type_id
            WHERE x.employee_id = @employeeId AND t.is_session_fee
              AND x.status = 'posted' AND x.doc_date BETWEEN @from AND @to
            """, new { employeeId, from, to }, cancellationToken: ct));
    }
}
