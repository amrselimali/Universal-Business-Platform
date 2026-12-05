using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IEmployeeAdvanceRepository
{
    /// <summary>
    /// صرف فوري بلا اعتماد — المسار الداخلي/النظامي (إعداد الاختبارات والمسارات
    /// النظامية التي تعتمد على الصرف الفوري): يبقى بسلوكه القديم حرفياً بلا
    /// فحوصات الحد/الأهلية/الرصيد. تدفقات الواجهة (شاشتا السلف والمصروفات)
    /// لا تستدعيه إطلاقاً منذ البند 8 — بل <c>CreateDraftAsync</c> ثم
    /// <c>ApproveAndDisburseAsync</c>.
    /// </summary>
    Task<EmployeeAdvance> CreateAndPostAsync(EmployeeAdvanceInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>
    /// طلب سلفة جديد (مسودة — البند 8): تحقق أساسي + حد مبدئي + أهلية الموظف،
    /// بلا قيد محاسبي وبلا حركة خزينة؛ الحالة 'draft' وjournal_entry_id = NULL.
    /// </summary>
    Task<EmployeeAdvance> CreateDraftAsync(EmployeeAdvanceInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>
    /// اعتماد طلب سلفة وصرفه (البند 8): فحوصات لحظة الصرف (الحد النهائي، أهلية
    /// الموظف، رصيد الخزينة المتاح، سلفة قائمة أخرى)، ثم إنشاء القيد وترحيله
    /// (نفس كود CreateAndPostAsync — مع بوابة الشفت كما هي)، ثم تحديث الصف
    /// إلى 'posted'، ثم توليد خطة الأقساط التلقائية في نفس المعاملة (البند 9).
    /// فصل المهام (المعتمِد ≠ المنشئ) يُفحص في الخدمة لا هنا.
    /// </summary>
    Task<EmployeeAdvance> ApproveAndDisburseAsync(Guid advanceId, Guid userId,
        CancellationToken ct = default);
    /// <summary>
    /// إنشاء سلفة وصرفها فوراً في معاملة واحدة — مسار الوضع الفوري ('immediate'):
    /// نفس خطوات <c>CreateDraftAsync</c> ثم <c>ApproveAndDisburseAsync</c> لكن
    /// ذرياً؛ فعند فشل الصرف لأي سبب (رصيد خزينة غير كافٍ، حد، أهلية) تتراجع
    /// العملية كاملة — لا صف سلفة ولا قيد ولا خطة أقساط. تراجع معاملتي
    /// (rollback) وليس حذفاً — لا يُستخدم DELETE.
    /// </summary>
    Task<EmployeeAdvance> CreateAndDisburseAsync(EmployeeAdvanceInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>رفض طلب سلفة بسبب إلزامي — الحالة 'rejected' (البند 8).</summary>
    Task<EmployeeAdvance> RejectAsync(Guid advanceId, string reason, Guid userId,
        CancellationToken ct = default);
    /// <summary>إلغاء مسودة من منشئها قبل الاعتماد — الحالة 'cancelled' (البند 8).</summary>
    Task<EmployeeAdvance> CancelDraftAsync(Guid advanceId, Guid userId,
        CancellationToken ct = default);
    /// <summary>سياسة السلف (صف واحد — 0249)؛ افتراضيات عند غياب الصف.</summary>
    Task<PayrollLoanSettings> GetLoanSettingsAsync(CancellationToken ct = default);
    /// <summary>حفظ سياسة السلف (upsert على الصف الواحد) — البند 8.</summary>
    Task<PayrollLoanSettings> SaveLoanSettingsAsync(PayrollLoanSettings settings, Guid userId,
        CancellationToken ct = default);
    /// <summary>جزاء موظف يُحمَّل على حساب علاجه — 0232.</summary>
    Task<EmployeeChargeResult> CreatePenaltyAsync(EmployeePenaltyInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>تسوية عجز خزينة تُحمَّل على حساب عجز الخزينة — 0232.</summary>
    Task<EmployeeChargeResult> CreateShortageSettlementAsync(TreasuryShortageInput input,
        Guid userId, CancellationToken ct = default);
    /// <summary>عجوزات شفت مفتوحة لخزينة بلا صف جزاء ولا تسوية — لمنتقي مصدر العجز (البند 12.3 — 0240).</summary>
    Task<IReadOnlyList<OpenShiftShortageRow>> ListOpenShiftShortagesAsync(Guid branchId,
        Guid treasuryId, CancellationToken ct = default);
    Task<EmployeeAdvance?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<EmployeeAdvance>> ListAsync(Guid branchId, DateTime? from, DateTime? to,
        int limit = 200, CancellationToken ct = default);

    /// <summary>سلف مع المسدد/المتبقي/الأقساط وحالة التسوية — 0226.</summary>
    Task<IReadOnlyList<EmployeeAdvanceRow>> ListDetailedAsync(EmployeeAdvanceFilter filter,
        CancellationToken ct = default);

    /// <summary>حركات تسوية سلفة — 0226.</summary>
    Task<IReadOnlyList<EmployeeAdvanceMovement>> ListMovementsAsync(Guid advanceId,
        CancellationToken ct = default);

    /// <summary>خطة أقساط السلفة — 0226.</summary>
    Task<IReadOnlyList<EmployeeAdvanceInstallment>> ListInstallmentsAsync(Guid advanceId,
        CancellationToken ct = default);

    /// <summary>تسجيلات جديدة على الحسابات المربوطة بالموظفين لم تُسوَّ بعد — 0226.</summary>
    Task<IReadOnlyList<EmployeeAdvancePosting>> ListLinkedPostingsAsync(EmployeeAdvanceFilter filter,
        CancellationToken ct = default);

    /// <summary>تسوية سلفة/تسجيل موظف بترحيل قيد محاسبي — 0226.</summary>
    Task<EmployeeAdvanceSettlement> SettleAsync(EmployeeAdvanceSettlementInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>ترحيل قيود تسويات «ضمن المرتب» المسودة عند ترحيل دورة المرتبات — 0235.</summary>
    Task<int> PostPendingPayrollSettlementsAsync(Guid payrollRunId, Guid userId,
        CancellationToken ct = default);
    /// <summary>ترحيل قيود تسويات «ضمن المرتب» داخل اتصال/معاملة خارجية — ليتحد ترحيل الدورة
    /// كاملاً في معاملة واحدة (البند 2).</summary>
    Task<int> PostPendingPayrollSettlementsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid payrollRunId, Guid userId, CancellationToken ct = default);
    /// <summary>صفوف تسويات الدورة المرحّلة (تسويات «ضمن المرتب» + استهلاك المحرك
    /// origin='engine') مع حالة قيد كل صف — لعكسها عند إعادة الفتح (البند 2).</summary>
    Task<IReadOnlyList<PayrollSettlementEntryRef>> ListPostedPayrollSettlementEntriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>إعادة journal_entry_id لصف تسوية إلى NULL (تحديث لا حذف) بعد عكس قيده
    /// عند إعادة الفتح — ليعيد الترحيل إنشاء قيده (البند 2).</summary>
    Task ClearSettlementJournalAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, CancellationToken ct = default);
    /// <summary>
    /// ترحيل قيد تصفية صفوف التصفير التي أنشأها إغلاق القائم للتسوية النهائية —
    /// مسار ترحيل بمحدد التسوية (لا بمحدد الدورة): قيد واحد لكل فرع — مدين
    /// <c>payroll_deductions_payable</c> (الحساب المقابل الممرَّر) / دائن حساب السلفة
    /// أو الجزاء لكل صف (نفس نمط قيد تسويات «ضمن المرتب» — البند 5). يثبّت القيد
    /// على كل صف، ويعيد معرّفات القيود المنشأة (فارغة إن لم توجد صفوف).
    /// </summary>
    Task<IReadOnlyList<Guid>> PostFinalSettlementClearingAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid settlementId, IReadOnlyList<FinalSettlementClearingRow> rows,
        Guid offsetAccountId, Guid userId, CancellationToken ct = default);
    /// <summary>
    /// إنشاء صف سلفة للمطالبة (الفائض فوق مستحقات التسوية النهائية) بقيدها المحاسبي
    /// أولاً — نفس نمط إنشاء السلفة القائم (القيد قبل دخول السايكل): مدين حساب
    /// السلفة الافتراضي / دائن <c>payroll_payable</c> (لا خروج نقدي — المطالبة ذمة
    /// على الموظف تُخصم من أي مرتب لاحق)، ثم صف <c>employee_advances</c> بحالة
    /// 'posted' مرتبط بقيدها — فيدخل دورة السلف (البند 5، القرار 2).
    /// </summary>
    Task<Guid> CreateSettlementClaimAdvanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid employeeId, decimal amount,
        DateOnly docDate, Guid chargeAccountId, Guid payableAccountId, Guid userId,
        CancellationToken ct = default);

    /// <summary>إنشاء خطة تقسيط للسلفة — 0226.</summary>
    Task<IReadOnlyList<EmployeeAdvanceInstallment>> CreatePlanAsync(EmployeeAdvancePlanInput input,
        Guid userId, CancellationToken ct = default);

    /// <summary>إنشاء خطة تقسيط لجزاء (موازٍ لخطة السلفة) — الإصلاح 1.</summary>
    Task<IReadOnlyList<EmployeePenaltyInstallment>> CreatePenaltyPlanAsync(PenaltyPlanInput input,
        Guid userId, CancellationToken ct = default);

    /// <summary>استهلاك أقساط السلف والجزاءات المخصومة في دورة مرتبات (upsert بلا حذف) — الإصلاح 1.</summary>
    Task<int> ConsumePayrollDeductionsAsync(PayrollEngineConsumptionInput input, Guid? userId,
        CancellationToken ct = default);

    /// <summary>الحسابات المربوطة بالشاشة (سلف/علاج) مع موظف كل حساب — 0227.</summary>
    Task<IReadOnlyList<EmployeeAdvanceLinkedAccount>> ListLinkedAccountsAsync(
        CancellationToken ct = default);

    /// <summary>ربط حساب بالشاشة (اختياريًا لموظف) — 0227.</summary>
    Task<EmployeeAdvanceLinkedAccount> AddLinkedAccountAsync(EmployeeAdvanceLinkedAccountInput input,
        Guid userId, CancellationToken ct = default);

    /// <summary>فك ربط حساب — 0227.</summary>
    Task RemoveLinkedAccountAsync(Guid id, CancellationToken ct = default);
}

/// <summary>
/// صرف سلفة لموظف من المصروفات التشغيلية: مدين الحساب المُختار (تحميل السلفة) / دائن الخزينة
/// أو حساب المقاصة لطريقة الدفع، مع ربط الموظف لكشف حسابه — 0084.
/// </summary>
public sealed partial class EmployeeAdvanceRepository : IEmployeeAdvanceRepository
{
    private readonly IDbConnectionFactory _factory;
    public EmployeeAdvanceRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<EmployeeAdvance> CreateAndPostAsync(EmployeeAdvanceInput input, Guid userId,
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

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var methodId = input.TreasuryMethodId == Guid.Empty
            ? null
            : input.TreasuryMethodId;

        Guid creditAccount;
        if (hasTreasury)
        {
            // الخزائن هي طرق الدفع: تُستخدم طريقة الخزينة الافتراضية تلقائياً — 0093.
            if (methodId is null)
                methodId = await OperatingExpenseRepository.DefaultMethodIdAsync(connection, tx,
                    input.TreasuryId!.Value, ct);

            var treasury = await connection.QuerySingleOrDefaultAsync<(Guid AccountId, Guid BranchId,
                bool IsCompanyWide, Guid? ClearingAccountId, bool Linked)>(new CommandDefinition("""
                SELECT t.account_id AS AccountId, t.branch_id AS BranchId,
                       t.is_company_wide AS IsCompanyWide,
                       m.clearing_account_id AS ClearingAccountId,
                       EXISTS (SELECT 1 FROM treasury_branches tb
                               WHERE tb.treasury_id = t.id
                                 AND tb.branch_id = @branchId) AS Linked
                FROM treasuries t
                LEFT JOIN treasury_methods m ON m.id = @methodId AND m.treasury_id = t.id
                WHERE t.id = @treasuryId AND t.is_active
                """, new { treasuryId = input.TreasuryId, methodId, branchId = input.BranchId }, tx,
                cancellationToken: ct));
            if (treasury.AccountId == Guid.Empty)
                throw new ValidationAppException("validation.treasury_not_found");
            if (!treasury.IsCompanyWide && treasury.BranchId != input.BranchId && !treasury.Linked)
                throw new ValidationAppException("validation.treasury_branch_mismatch");

            creditAccount = treasury.ClearingAccountId ?? treasury.AccountId;
        }
        else
        {
            // مصدر الصرف **حساب من الشجرة** بدل الخزينة (0232): يجب أن يكون ورقيًا ونشطًا.
            creditAccount = input.CreditAccountId!.Value;
            var postable = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM accounts WHERE id = @id AND is_active AND NOT is_group)",
                new { id = creditAccount }, tx, cancellationToken: ct));
            if (!postable)
                throw new ValidationAppException("validation.expense_account_not_postable");
            methodId = null;
        }

        var chargeAccount = input.ChargeAccountId is { } c && c != Guid.Empty ? c : (Guid?)null;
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

        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('EMPLOYEE_ADVANCE'::varchar, @branchId::uuid,
                                        @date::date, 'ADV'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = input.DocDate.Date }, tx,
            cancellationToken: ct));

        var id = Guid.CreateVersion7();
        var entryId = await CreateDisbursementEntryAsync(connection, tx, input.BranchId, id,
            docNo, input.DocDate, input.Amount, chargeAccount.Value, creditAccount,
            input.PostImmediately, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id, treasury_method_id,
                 charge_account_id, amount, status, journal_entry_id, notes, created_by,
                 posted_at, posted_by)
            VALUES (@id, @branchId, @docNo, @date, @employeeId, @treasuryId, @methodId,
                    @charge, @amount, 'posted', @entryId, @notes, @userId, now(), @userId)
            """, new { id, branchId = input.BranchId, docNo, date = input.DocDate.Date,
                employeeId = input.EmployeeId,
                treasuryId = hasTreasury ? input.TreasuryId : (Guid?)null,
                methodId, charge = chargeAccount.Value,
                amount = input.Amount, entryId, notes = input.Notes, userId }, tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    /// <summary>
    /// إنشاء قيد صرف السلفة وترحيله — نفس كود <c>CreateAndPostAsync</c> حرفياً
    /// (يُعاد استخدامه عند الصرف بعد الاعتماد في <c>ApproveAndDisburseAsync</c>):
    /// مدين حساب السلفة / دائن حساب الخزينة أو المقاصة، مع بوابة الشفت كما هي —
    /// من شاشة «سلف وجزاءات الموظفين» فوري دائماً (0232)، ومن شاشة المصروفات
    /// التشغيلية مسودة على الشفت المفتوح تُعتمد مع اعتماد المراجعة (0220).
    /// </summary>
    internal static async Task<Guid> CreateDisbursementEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid advanceId, string docNo, DateTime docDate,
        decimal amount, Guid chargeAccount, Guid creditAccount, bool postImmediately,
        Guid userId, CancellationToken ct)
    {
        var entryId = Guid.CreateVersion7();
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'cash' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var description = $"سلفة موظف {docNo}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'employee_advance', @id, @amount, @amount, @userId)
            """, new { entryId, journalId, branchId, date = docDate.Date,
                docNo, description, id = advanceId, amount, userId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @charge, @description, @amount, 0, @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @date)
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
                charge = chargeAccount, credit = creditAccount, description,
                amount, branchId, date = docDate.Date }, tx,
            cancellationToken: ct));

        if (!postImmediately
            && await ShiftPostingGate.TryDeferAsync(connection, tx, branchId, entryId, ct))
        {
            // مسودة مرتبطة بالشفت — لا ترحيل الآن.
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
                cancellationToken: ct));
        }

        return entryId;
    }

    public async Task<EmployeeAdvance?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<EmployeeAdvance>(new CommandDefinition("""
            SELECT a.id AS Id, a.branch_id AS BranchId, b.name_ar AS BranchName, a.doc_no AS DocNo,
                   a.doc_date AS DocDate, a.employee_id AS EmployeeId, e.name_ar AS EmployeeName,
                   a.treasury_id AS TreasuryId, t.name_ar AS TreasuryName,
                   a.treasury_method_id AS TreasuryMethodId, m.name_ar AS MethodName,
                   a.charge_account_id AS ChargeAccountId, acc.name_ar AS ChargeAccountName,
                   a.amount AS Amount, a.status AS Status, a.journal_entry_id AS JournalEntryId,
                   a.notes AS Notes, a.created_at AS CreatedAt, a.posted_at AS PostedAt,
                   a.created_by AS CreatedBy, a.approved_by AS ApprovedBy,
                   a.approved_at AS ApprovedAt,
                   a.requested_installments AS RequestedInstallments,
                   a.credit_account_id AS CreditAccountId
            FROM employee_advances a
            JOIN branches b ON b.id = a.branch_id
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN treasuries t ON t.id = a.treasury_id
            LEFT JOIN treasury_methods m ON m.id = a.treasury_method_id
            JOIN accounts acc ON acc.id = a.charge_account_id
            WHERE a.id = @id
            """, new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<EmployeeAdvance>> ListAsync(Guid branchId, DateTime? from,
        DateTime? to, int limit = 200, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvance>(new CommandDefinition("""
            SELECT a.id AS Id, a.branch_id AS BranchId, a.doc_no AS DocNo, a.doc_date AS DocDate,
                   a.employee_id AS EmployeeId, e.name_ar AS EmployeeName, a.treasury_id AS TreasuryId,
                   t.name_ar AS TreasuryName, a.charge_account_id AS ChargeAccountId,
                   acc.name_ar AS ChargeAccountName, a.amount AS Amount, a.status AS Status,
                   a.notes AS Notes, a.created_at AS CreatedAt
            FROM employee_advances a
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN treasuries t ON t.id = a.treasury_id
            JOIN accounts acc ON acc.id = a.charge_account_id
            WHERE a.branch_id = @branchId
              AND (@from::date IS NULL OR a.doc_date >= @from)
              AND (@to::date IS NULL OR a.doc_date <= @to)
            ORDER BY a.created_at DESC
            LIMIT @limit
            """, new { branchId, from, to, limit }, cancellationToken: ct))).ToList();
    }
}
