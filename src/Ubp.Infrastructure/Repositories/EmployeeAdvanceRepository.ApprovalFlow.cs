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
                treasuryId, draft.BranchId, draft.Amount, null, ct, methodId);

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
                input.TreasuryId!.Value, input.BranchId, input.Amount, null, ct, methodId);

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
}
