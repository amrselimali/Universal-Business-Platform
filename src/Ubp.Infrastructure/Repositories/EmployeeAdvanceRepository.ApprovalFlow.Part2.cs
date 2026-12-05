using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    public async Task<EmployeeAdvance> RejectAsync(Guid advanceId, string reason, Guid userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var draft = await LoadDraftAsync(connection, tx, advanceId, ct)
            ?? throw new ValidationAppException("validation.advance_not_found");
        if (draft.Status != "draft")
            throw new ValidationAppException("validation.advance_not_draft");

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances SET status = 'rejected', rejection_reason = @reason
            WHERE id = @id
            """, new { reason = reason.Trim(), id = advanceId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (await GetAsync(advanceId, ct))!;
    }

    public async Task<EmployeeAdvance> CancelDraftAsync(Guid advanceId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var draft = await LoadDraftAsync(connection, tx, advanceId, ct)
            ?? throw new ValidationAppException("validation.advance_not_found");
        if (draft.Status != "draft")
            throw new ValidationAppException("validation.advance_not_draft");
        if (draft.CreatedBy is null || draft.CreatedBy != userId)
            throw new ForbiddenException();

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances SET status = 'cancelled' WHERE id = @id
            """, new { id = advanceId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (await GetAsync(advanceId, ct))!;
    }

    public async Task<PayrollLoanSettings> GetLoanSettingsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await GetLoanSettingsCoreAsync(connection, null, ct);
    }

    public async Task<PayrollLoanSettings> SaveLoanSettingsAsync(PayrollLoanSettings settings,
        Guid userId, CancellationToken ct = default)
    {
        ValidateLoanSettings(settings);
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // الصف الواحد: تحديثه إن وُجد، وإلا إدراجه.
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_loan_settings
            SET max_months = @MaxMonths, max_amount = @MaxAmount,
                limit_basis = @LimitBasis, allow_multiple_open = @AllowMultipleOpen,
                limit_scope = @LimitScope, default_installments = @DefaultInstallments,
                default_every_months = @DefaultEveryMonths,
                first_due_in_months = @FirstDueInMonths,
                approval_mode = @ApprovalMode,
                updated_by = @userId, updated_at = now()
            WHERE id = (SELECT id FROM payroll_loan_settings ORDER BY updated_at, id LIMIT 1)
            """, new
        {
            settings.MaxMonths, settings.MaxAmount,
            settings.LimitBasis, settings.AllowMultipleOpen, settings.LimitScope,
            settings.DefaultInstallments, settings.DefaultEveryMonths,
            settings.FirstDueInMonths, settings.ApprovalMode, userId
        }, tx, cancellationToken: ct));
        if (updated == 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_loan_settings
                    (id, max_months, max_amount, limit_basis, allow_multiple_open,
                     limit_scope, default_installments, default_every_months,
                     first_due_in_months, approval_mode, updated_by)
                VALUES (@id, @MaxMonths, @MaxAmount, @LimitBasis, @AllowMultipleOpen,
                        @LimitScope, @DefaultInstallments, @DefaultEveryMonths,
                        @FirstDueInMonths, @ApprovalMode, @userId)
                """, new
            {
                id = Guid.CreateVersion7(),
                settings.MaxMonths, settings.MaxAmount,
                settings.LimitBasis, settings.AllowMultipleOpen, settings.LimitScope,
                settings.DefaultInstallments, settings.DefaultEveryMonths,
                settings.FirstDueInMonths, settings.ApprovalMode, userId
            }, tx, cancellationToken: ct));

        var saved = await GetLoanSettingsCoreAsync(connection, tx, ct);
        await tx.CommitAsync(ct);
        return saved;
    }

    private static async Task<DraftRow?> LoadDraftAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid advanceId, CancellationToken ct) =>
        await connection.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, doc_no AS DocNo, doc_date AS DocDate,
                   employee_id AS EmployeeId, treasury_id AS TreasuryId,
                   treasury_method_id AS TreasuryMethodId,
                   credit_account_id AS CreditAccountId,
                   charge_account_id AS ChargeAccountId, amount AS Amount,
                   status AS Status, created_by AS CreatedBy,
                   post_immediately AS PostImmediately,
                   requested_installments AS RequestedInstallments
            FROM employee_advances WHERE id = @advanceId FOR UPDATE
            """, new { advanceId }, tx, cancellationToken: ct));

    /// <summary>
    /// تحقق مصدر الصرف وحساب التحميل — نفس تحقق <c>CreateAndPostAsync</c>:
    /// الخزينة موجودة ونشطة وفرعها يطابق أو شركة-wide أو مربوطة (مع طريقة
    /// الدفع الافتراضية للخزينة)، أو حساب الشجرة ورقي ونشط؛ وحساب التحميل
    /// المختار أو الافتراضي employee_advances من posting_defaults.
    /// </summary>
    private static async Task<(Guid CreditAccount, Guid ChargeAccount, Guid? MethodId)>
        ResolveDisbursementAccountsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
            Guid branchId, Guid? treasuryId, Guid? treasuryMethodId, Guid? creditAccountId,
            Guid? chargeAccountId, CancellationToken ct)
    {
        var hasTreasury = treasuryId is { } requestedTreasury && requestedTreasury != Guid.Empty;
        var hasCreditAccount = creditAccountId is { } requestedCredit
                               && requestedCredit != Guid.Empty;
        if (!hasTreasury && !hasCreditAccount)
            throw new ValidationAppException("validation.required_fields");

        var methodId = treasuryMethodId == Guid.Empty ? null : treasuryMethodId;

        Guid creditAccount;
        if (hasTreasury)
        {
            if (methodId is null)
                methodId = await OperatingExpenseRepository.DefaultMethodIdAsync(connection, tx,
                    treasuryId!.Value, ct);

            var treasury = await connection.QuerySingleOrDefaultAsync<(Guid AccountId,
                Guid BranchId, bool IsCompanyWide, Guid? ClearingAccountId, bool Linked)>(new CommandDefinition("""
                SELECT t.account_id AS AccountId, t.branch_id AS BranchId,
                       t.is_company_wide AS IsCompanyWide,
                       m.clearing_account_id AS ClearingAccountId,
                       EXISTS (SELECT 1 FROM treasury_branches tb
                               WHERE tb.treasury_id = t.id
                                 AND tb.branch_id = @branchId) AS Linked
                FROM treasuries t
                LEFT JOIN treasury_methods m ON m.id = @methodId AND m.treasury_id = t.id
                WHERE t.id = @treasuryId AND t.is_active
                """, new { treasuryId, methodId, branchId }, tx, cancellationToken: ct));
            if (treasury.AccountId == Guid.Empty)
                throw new ValidationAppException("validation.treasury_not_found");
            if (!treasury.IsCompanyWide && treasury.BranchId != branchId && !treasury.Linked)
                throw new ValidationAppException("validation.treasury_branch_mismatch");

            creditAccount = treasury.ClearingAccountId ?? treasury.AccountId;
        }
        else
        {
            creditAccount = creditAccountId!.Value;
            var postable = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM accounts WHERE id = @id AND is_active AND NOT is_group)",
                new { id = creditAccount }, tx, cancellationToken: ct));
            if (!postable)
                throw new ValidationAppException("validation.expense_account_not_postable");
            methodId = null;
        }

        var chargeAccount = chargeAccountId is { } c && c != Guid.Empty ? c : (Guid?)null;
        if (chargeAccount is null)
        {
            chargeAccount = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
                new { key = PostingKeys.EmployeeAdvances }, tx, cancellationToken: ct));
            if (chargeAccount is null || chargeAccount == Guid.Empty)
                throw new ValidationAppException("validation.posting_account_missing",
                    new Dictionary<string, string>
                    {
                        ["key"] = PostingKeys.EmployeeAdvances, ["module"] = "expenses"
                    });
        }

        return (creditAccount, chargeAccount.Value, methodId);
    }

    /// <summary>
    /// أهلية الموظف للسلفة: موظف نشط (employees.is_active) + ملف مرتب — إن وُجد —
    /// غير موقوف/منتهٍ ولم ينتهِ تاريخ خدمته قبل تاريخ الطلب.
    /// </summary>
    private static async Task AssertEmployeeEligibleAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid employeeId, DateTime docDate, CancellationToken ct)
    {
        var active = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT is_active FROM employees WHERE id = @employeeId",
            new { employeeId }, tx, cancellationToken: ct));
        if (active is null)
            throw new ValidationAppException("validation.employee_not_found");
        if (active == false)
            throw new ValidationAppException("validation.employee_not_active");

        var profile = await connection.QuerySingleOrDefaultAsync<(string? Status,
            DateOnly? ServiceEndDate)>(new CommandDefinition("""
            SELECT status AS Status, service_end_date AS ServiceEndDate
            FROM payroll_employee_profiles WHERE employee_id = @employeeId
            """, new { employeeId }, tx, cancellationToken: ct));
        if (profile.Status is PayrollEmployeeStatuses.Suspended
            or PayrollEmployeeStatuses.Terminated)
            throw new ValidationAppException("validation.employee_payroll_suspended");
        if (profile.ServiceEndDate is { } end && end < DateOnly.FromDateTime(docDate))
            throw new ValidationAppException("validation.employee_payroll_suspended");
    }
}
