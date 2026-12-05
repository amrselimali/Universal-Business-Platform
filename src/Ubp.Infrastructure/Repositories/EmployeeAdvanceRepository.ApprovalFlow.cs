using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// سير اعتماد السلف قبل الصرف (البند 8) + الخطة التلقائية عند الصرف (البند 9).
/// الحالات: draft (طلب — بلا قيد) ← posted (مصروفة — القيد منشأ ومرحّل)؛
/// وrejected (مرفوضة بسبب إلزامي) وcancelled (ملغاة من المنشئ قبل الاعتماد).
/// القيمة 'approved' محجوزة في فحص الحالة (0248) لاتساق السير.
/// المحرك لا يرى إلا 'posted' أصلاً (ListDueAdvanceInstallmentsAsync) فالمسودات
/// لا تدخل الحساب تلقائياً بلا أي تغيير في المحرك.
/// </summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>صف سلفة (مسودة) مقفول للتحديث عند الاعتماد/الرفض/الإلغاء.</summary>
    private sealed class DraftRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public string? DocNo { get; set; }
        public DateTime DocDate { get; set; }
        public Guid EmployeeId { get; set; }
        public Guid? TreasuryId { get; set; }
        public Guid? TreasuryMethodId { get; set; }
        public Guid? CreditAccountId { get; set; }
        public Guid ChargeAccountId { get; set; }
        public decimal Amount { get; set; }
        public string Status { get; set; } = "draft";
        public Guid? CreatedBy { get; set; }
        public bool PostImmediately { get; set; }
        public int? RequestedInstallments { get; set; }
    }

    public async Task<EmployeeAdvance> CreateDraftAsync(EmployeeAdvanceInput input, Guid userId,
        CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        var hasTreasury = input.TreasuryId is { } requestedTreasury
                          && requestedTreasury != Guid.Empty;
        var hasCreditAccount = input.CreditAccountId is { } requestedCredit
                               && requestedCredit != Guid.Empty;
        if (!hasTreasury && !hasCreditAccount)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.advance_amount");
        if (input.RequestedInstallments is < 1 or > 120)
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // التحقق الأساسي فقط + الحد المبدئي + أهلية الموظف — بلا قيد محاسبي
        // وبلا إدخال في treasury_movements.
        var (_, chargeAccount, methodId) = await ResolveDisbursementAccountsAsync(connection,
            tx, input.BranchId, input.TreasuryId, input.TreasuryMethodId,
            input.CreditAccountId, input.ChargeAccountId, ct);
        await AssertEmployeeEligibleAsync(connection, tx, input.EmployeeId, input.DocDate, ct);
        await AssertAdvanceLimitAsync(connection, tx, input.EmployeeId, input.DocDate,
            input.Amount, ct);

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMPLOYEE_ADVANCE'::varchar, @branchId::uuid,
                                        @date::date, 'ADV'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));

        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id, treasury_method_id,
                 credit_account_id, charge_account_id, amount, status, journal_entry_id,
                 notes, created_by, requested_installments, post_immediately)
            VALUES (@id, @branchId, @docNo, @date, @employeeId, @treasuryId, @methodId,
                    @creditAccountId, @charge, @amount, 'draft', NULL, @notes, @userId,
                    @requestedInstallments, @postImmediately)
            """, new
        {
            id, branchId = input.BranchId, docNo, date = input.DocDate.Date,
            employeeId = input.EmployeeId,
            treasuryId = hasTreasury ? input.TreasuryId : (Guid?)null,
            methodId,
            creditAccountId = hasTreasury ? (Guid?)null : input.CreditAccountId,
            charge = chargeAccount, amount = input.Amount, notes = input.Notes, userId,
            requestedInstallments = input.RequestedInstallments,
            postImmediately = input.PostImmediately
        }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    public async Task<EmployeeAdvance> ApproveAndDisburseAsync(Guid advanceId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var draft = await LoadDraftAsync(connection, tx, advanceId, ct)
            ?? throw new ValidationAppException("validation.advance_not_found");
        if (draft.Status != "draft")
            throw new ValidationAppException("validation.advance_not_draft");

        // فحوصات لحظة الصرف — بالمبالغ القائمة لحظتها.
        await AssertEmployeeEligibleAsync(connection, tx, draft.EmployeeId, draft.DocDate, ct);
        await AssertAdvanceLimitAsync(connection, tx, draft.EmployeeId, draft.DocDate,
            draft.Amount, ct);
        var (creditAccount, chargeAccount, methodId) =
            await ResolveDisbursementAccountsAsync(connection, tx, draft.BranchId,
                draft.TreasuryId, draft.TreasuryMethodId, draft.CreditAccountId,
                draft.ChargeAccountId, ct);
        // رصيد الخزينة المتاح — نفس فحص المصروفات التشغيلية (البند 1)؛
        // مصدر الصرف من حساب الشجرة بلا خزينة فلا فحص رصيد.
        if (draft.TreasuryId is { } treasuryId)
            await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, tx,
                treasuryId, draft.Amount, null, ct);

        // إنشاء القيد وترحيله — نفس كود CreateAndPostAsync (بوابة الشفت كما هي).
        var entryId = await CreateDisbursementEntryAsync(connection, tx, draft.BranchId,
            draft.Id, draft.DocNo ?? "", draft.DocDate, draft.Amount, chargeAccount,
            creditAccount, draft.PostImmediately, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances
            SET status = 'posted', journal_entry_id = @entryId,
                treasury_method_id = @methodId,
                approved_by = @userId, approved_at = now(),
                posted_at = now(), posted_by = @userId
            WHERE id = @id
            """, new { entryId, methodId, userId, id = draft.Id }, tx, cancellationToken: ct));

        // البند 9 — الخطة التلقائية في نفس المعاملة: عدد الأقساط المطلوب في
        // الطلب إن حُدِّد، وإلا افتراضي الإعدادات؛ وأول استحقاق = تاريخ
        // المستند + first_due_in_months شهراً؛ والإجمالي = المبلغ المصروف.
        var settings = await GetLoanSettingsCoreAsync(connection, tx, ct);
        var count = Math.Clamp(
            draft.RequestedInstallments ?? settings.DefaultInstallments, 1, 120);
        await CreatePlanCoreAsync(connection, tx, new EmployeeAdvancePlanInput
        {
            AdvanceId = draft.Id,
            Count = count,
            EveryMonths = settings.DefaultEveryMonths,
            FirstDueDate = draft.DocDate.AddMonths(settings.FirstDueInMonths),
            TotalAmount = draft.Amount
        }, userId, ct);

        await tx.CommitAsync(ct);
        return (await GetAsync(advanceId, ct))!;
    }

    /// <summary>
    /// إنشاء سلفة وصرفها فوراً في معاملة واحدة — مسار الوضع الفوري ('immediate'):
    /// نفس خطوات <c>CreateDraftAsync</c> ثم <c>ApproveAndDisburseAsync</c>
    /// (تحقق الحسابات والأهلية والحد، فحص رصيد الخزينة، إنشاء القيد وترحيله،
    /// تحديث الصف إلى 'posted'، الخطة التلقائية) لكن داخل اتصال/معاملة
    /// واحدة؛ فعند فشل الصرف لأي سبب تتراجع العملية كاملة — لا صف سلفة
    /// ولا قيد ولا خطة أقساط، ويظهر للمستخدم رسالة الخطأ فقط ليعيد المحاولة
    /// بعد إصلاح السبب. هذا تراجع معاملتي (rollback) وليس حذفاً — لا يُستخدم
    /// DELETE. وعدّاد أرقام المستندات نفسه معاملتي (جدول لا sequence) فلا
    /// يُستهلك رقم عند التراجع. وضع المسودة بلا تغيير: <c>CreateDraftAsync</c>
    /// وحده كما هو.
    /// </summary>
    public async Task<EmployeeAdvance> CreateAndDisburseAsync(EmployeeAdvanceInput input,
        Guid userId, CancellationToken ct = default)
    {
        if (input.BranchId == Guid.Empty || input.EmployeeId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        var hasTreasury = input.TreasuryId is { } requestedTreasury
                          && requestedTreasury != Guid.Empty;
        var hasCreditAccount = input.CreditAccountId is { } requestedCredit
                               && requestedCredit != Guid.Empty;
        if (!hasTreasury && !hasCreditAccount)
            throw new ValidationAppException("validation.required_fields");
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.advance_amount");
        if (input.RequestedInstallments is < 1 or > 120)
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // كل الفحوصات قبل أي إدراج — نفس فحوصات الإنشاء ولحظة الصرف.
        var (creditAccount, chargeAccount, methodId) = await ResolveDisbursementAccountsAsync(
            connection, tx, input.BranchId, input.TreasuryId, input.TreasuryMethodId,
            input.CreditAccountId, input.ChargeAccountId, ct);
        await AssertEmployeeEligibleAsync(connection, tx, input.EmployeeId, input.DocDate, ct);
        await AssertAdvanceLimitAsync(connection, tx, input.EmployeeId, input.DocDate,
            input.Amount, ct);
        // رصيد الخزينة المتاح — نفس فحص لحظة الصرف؛ مصدر الصرف من حساب
        // الشجرة بلا خزينة فلا فحص رصيد.
        if (hasTreasury)
            await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, tx,
                input.TreasuryId!.Value, input.Amount, null, ct);

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMPLOYEE_ADVANCE'::varchar, @branchId::uuid,
                                        @date::date, 'ADV'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));

        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id, treasury_method_id,
                 credit_account_id, charge_account_id, amount, status, journal_entry_id,
                 notes, created_by, requested_installments, post_immediately)
            VALUES (@id, @branchId, @docNo, @date, @employeeId, @treasuryId, @methodId,
                    @creditAccountId, @charge, @amount, 'draft', NULL, @notes, @userId,
                    @requestedInstallments, @postImmediately)
            """, new
        {
            id, branchId = input.BranchId, docNo, date = input.DocDate.Date,
            employeeId = input.EmployeeId,
            treasuryId = hasTreasury ? input.TreasuryId : (Guid?)null,
            methodId,
            creditAccountId = hasTreasury ? (Guid?)null : input.CreditAccountId,
            charge = chargeAccount, amount = input.Amount, notes = input.Notes, userId,
            requestedInstallments = input.RequestedInstallments,
            postImmediately = input.PostImmediately
        }, tx, cancellationToken: ct));

        // إنشاء القيد وترحيله — نفس كود ApproveAndDisburseAsync (بوابة الشفت كما هي).
        var entryId = await CreateDisbursementEntryAsync(connection, tx, input.BranchId,
            id, docNo ?? "", input.DocDate, input.Amount, chargeAccount,
            creditAccount, input.PostImmediately, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances
            SET status = 'posted', journal_entry_id = @entryId,
                treasury_method_id = @methodId,
                approved_by = @userId, approved_at = now(),
                posted_at = now(), posted_by = @userId
            WHERE id = @id
            """, new { entryId, methodId, userId, id }, tx, cancellationToken: ct));

        // الخطة التلقائية (البند 9) — نفس كود ApproveAndDisburseAsync.
        var settings = await GetLoanSettingsCoreAsync(connection, tx, ct);
        var count = Math.Clamp(
            input.RequestedInstallments ?? settings.DefaultInstallments, 1, 120);
        await CreatePlanCoreAsync(connection, tx, new EmployeeAdvancePlanInput
        {
            AdvanceId = id,
            Count = count,
            EveryMonths = settings.DefaultEveryMonths,
            FirstDueDate = input.DocDate.AddMonths(settings.FirstDueInMonths),
            TotalAmount = input.Amount
        }, userId, ct);

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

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

    /// <summary>
    /// الحد المرتبط بالراتب (من payroll_loan_settings — بلا ثوابت في الكود):
    /// المبلغ المطلوب (+ القائم حسب النطاق) ≤ max_months × الراتب الشهري
    /// و≤ max_amount إن حُدِّد. الراتب بنفس نمط الحساب: عقد معتمد متداخل مع
    /// تاريخ الطلب، الأحدث EffectiveFrom؛ وبلا عقد معتمد → رفض
    /// PAYROLL_CONTRACT_NOT_APPROVED. والقائم = متبقي السلف المصروفة
    /// (status='posted' ناقص تسوياتها) + متبقي الجزاءات المفتوحة إن كان
    /// النطاق تراكمياً. وسلفة ثانية قائمة ممنوعة إن كان allow_multiple_open
    /// false.
    /// </summary>
    private static async Task AssertAdvanceLimitAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid employeeId, DateTime docDate, decimal requestedAmount,
        CancellationToken ct)
    {
        var settings = await GetLoanSettingsCoreAsync(connection, tx, ct);

        if (!settings.AllowMultipleOpen)
        {
            var hasOpen = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT 1 FROM employee_advances a
                    WHERE a.employee_id = @employeeId AND a.status = 'posted'
                      AND a.amount - COALESCE((SELECT SUM(s.amount)
                                               FROM employee_advance_settlements s
                                               WHERE s.advance_id = a.id), 0) > 0.005)
                """, new { employeeId }, tx, cancellationToken: ct));
            if (hasOpen)
                throw new ValidationAppException("validation.advance_multiple_open");
        }

        var contract = await connection.QuerySingleOrDefaultAsync<(decimal Gross,
            decimal? Insurable, bool Approved)>(new CommandDefinition("""
            SELECT gross_salary AS Gross, insurable_salary AS Insurable,
                   is_approved AS Approved
            FROM employee_contracts
            WHERE employee_id = @employeeId
              AND effective_from <= @date
              AND (effective_to IS NULL OR effective_to >= @date)
            ORDER BY effective_from DESC LIMIT 1
            """, new { employeeId, date = docDate.Date }, tx, cancellationToken: ct));
        if (!contract.Approved)
            throw new ValidationAppException("validation.payroll_contract_not_approved");
        var salary = settings.LimitBasis == PayrollLoanLimitBases.Insurable
            ? contract.Insurable ?? contract.Gross
            : contract.Gross;

        var limit = settings.MaxMonths * salary;
        if (settings.MaxAmount is { } cap && cap < limit)
            limit = cap;

        var outstandingAdvances = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
                SELECT COALESCE(SUM(a.amount - COALESCE((SELECT SUM(s.amount)
                    FROM employee_advance_settlements s
                    WHERE s.advance_id = a.id), 0)), 0)
                FROM employee_advances a
                WHERE a.employee_id = @employeeId AND a.status = 'posted'
                """, new { employeeId }, tx, cancellationToken: ct));
        var outstanding = outstandingAdvances;
        if (settings.LimitScope == PayrollLoanLimitScopes.TotalOutstanding)
        {
            var outstandingPenalties = await connection.ExecuteScalarAsync<decimal>(
                new CommandDefinition("""
                    SELECT COALESCE(SUM(p.amount - COALESCE((SELECT SUM(s.amount)
                        FROM employee_advance_settlements s
                        WHERE s.source_line_id = p.source_line_id), 0)), 0)
                    FROM employee_penalties p
                    WHERE p.employee_id = @employeeId
                    """, new { employeeId }, tx, cancellationToken: ct));
            outstanding += outstandingPenalties;
        }

        var total = requestedAmount + outstanding;
        if (total > limit + 0.005m)
            throw new ValidationAppException("validation.advance_limit_exceeded",
                new Dictionary<string, string>
                {
                    ["limit"] = limit.ToString("N2"),
                    ["requested"] = total.ToString("N2")
                });
    }

    private static async Task<PayrollLoanSettings> GetLoanSettingsCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<PayrollLoanSettings>(
            new CommandDefinition("""
                SELECT max_months AS MaxMonths, max_amount AS MaxAmount,
                       limit_basis AS LimitBasis,
                       allow_multiple_open AS AllowMultipleOpen,
                       limit_scope AS LimitScope,
                       default_installments AS DefaultInstallments,
                       default_every_months AS DefaultEveryMonths,
                       first_due_in_months AS FirstDueInMonths,
                       approval_mode AS ApprovalMode,
                       updated_by AS UpdatedBy, updated_at AS UpdatedAt
                FROM payroll_loan_settings LIMIT 1
                """, transaction: tx, cancellationToken: ct));
        return row ?? PayrollLoanSettings.Defaults();
    }

    private static void ValidateLoanSettings(PayrollLoanSettings settings)
    {
        if (settings.MaxMonths <= 0 || settings.MaxMonths > 100
            || (settings.MaxAmount is { } cap && cap <= 0)
            || !PayrollLoanLimitBases.IsValid(settings.LimitBasis)
            || !PayrollLoanLimitScopes.IsValid(settings.LimitScope)
            || settings.DefaultInstallments is < 1 or > 120
            || settings.DefaultEveryMonths is < 1 or > 12
            || settings.FirstDueInMonths is < 0 or > 12
            || !PayrollLoanApprovalModes.IsValid(settings.ApprovalMode))
            throw new ValidationAppException("validation.loan_settings_invalid");
    }
}
