using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IPayrollRunRepository
{
    Task<Guid> CreateAsync(PayrollRun run, Guid? userId, CancellationToken ct = default);
    /// <summary>إدراج الدورة داخل اتصال/معاملة خارجية — ليتحد فحص التداخل والإدراج
    /// ذرياً عند الإنشاء (حارس 0260).</summary>
    Task<Guid> CreateAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, PayrollRun run,
        Guid? userId, CancellationToken ct = default);
    /// <summary>حارس تكرار الفترة (0260): معرّف دورة REGULAR غير ملغاة بنفس الفرع/المجموعة
    /// وفترة مرتب متداخلة — أو null. يُستخدم عند الإنشاء لمنع دورتين لنفس الشهر.</summary>
    Task<Guid?> FindOverlappingRunIdAsync(Guid branchId, Guid? groupId, DateOnly salaryFrom,
        DateOnly salaryTo, Guid? excludeRunId, CancellationToken ct = default);
    /// <summary>حارس تكرار الفترة (0260) داخل اتصال/معاملة خارجية — ليتحد الفحص
    /// والإدراج ذرياً عند الإنشاء.</summary>
    Task<Guid?> FindOverlappingRunIdAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid branchId, Guid? groupId, DateOnly salaryFrom, DateOnly salaryTo, Guid? excludeRunId,
        CancellationToken ct = default);
    /// <summary>حارس الدفع المزدوج (0260): معرّف دورة *مرحّلة* (posted/partially_paid/
    /// paid/closed) بنفس الفرع/المجموعة وفترة متداخلة — أو null. يُفحص قبل الترحيل
    /// فيغطي قواعد قديمة أُنشئ فيها تكرار تاريخي قبل الفهرس الفريد الجزئي.</summary>
    Task<Guid?> FindOverlappingPostedRunIdAsync(Guid branchId, Guid? groupId, DateOnly salaryFrom,
        DateOnly salaryTo, Guid excludeRunId, CancellationToken ct = default);
    /// <summary>حارس الدفع المزدوج (0260) داخل اتصال/معاملة خارجية — ليُفحص التداخل
    /// بعد القفل الاستشاري داخل معاملة الترحيل نفسها.</summary>
    Task<Guid?> FindOverlappingPostedRunIdAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid branchId, Guid? groupId, DateOnly salaryFrom, DateOnly salaryTo, Guid excludeRunId,
        CancellationToken ct = default);
    /// <summary>قفل نتائج الدورة وإرجاع صافي كل موظف داخل معاملة الصرف (المشكلة 5):
    /// يمنع دفعتين متزامنتين من تجاوز صافي الموظف لأن كل معاملة ترى الأخرى.</summary>
    Task<IReadOnlyDictionary<Guid, decimal>> LockPaymentBalancesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid payrollRunId, CancellationToken ct = default);
    /// <summary>مجموع الدفعات المسجَّلة لكل موظف داخل معاملة الصرف نفسها — تُقرأ بعد
    /// قفل النتائج فتكون القيمة نهائية وقابلة للاعتماد.</summary>
    Task<IReadOnlyDictionary<Guid, decimal>> SumPaymentsForRunAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid payrollRunId, CancellationToken ct = default);
    Task<PayrollRun?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollRun>> ListAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PayrollResult>> ListResultsAsync(Guid payrollRunId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollPayment>> ListPaymentsAsync(Guid payrollRunId, CancellationToken ct = default);
    Task<PayrollJournalLink?> GetJournalLinkAsync(Guid payrollRunId, Guid employeeId, CancellationToken ct = default);
    /// <summary>رابط الاستحقاق المعكوس للدورة+الموظف (بعد إعادة الفتح) — يُستخدم
    /// لاشتقاق <c>source_id</c> جديد حتمي عند إعادة الترحيل، فلا يصطدم القيد الجديد
    /// بالفهرس الفريد مع القيد الأصلي المعكوس (إصلاح أ).</summary>
    Task<PayrollJournalLink?> GetReversedJournalLinkAsync(Guid payrollRunId, Guid employeeId, CancellationToken ct = default);
    Task SaveJournalLinkAsync(Guid payrollRunId, Guid employeeId, Guid journalEntryId, string postingType, CancellationToken ct = default);
    /// <summary>رابط قيد استحقاق فرع في الدورة (posting_type = accrual) — 0309:
    /// صف لكل (دورة، نوع، فرع).</summary>
    Task<PayrollJournalLink?> GetRunJournalLinkAsync(Guid payrollRunId, string postingType,
        Guid branchId, CancellationToken ct = default);
    /// <summary>رابط قيد استحقاق الفرع المعكوس — لاشتقاق source_id جديد عند إعادة الترحيل.</summary>
    Task<PayrollJournalLink?> GetReversedRunJournalLinkAsync(Guid payrollRunId, string postingType,
        Guid branchId, CancellationToken ct = default);
    /// <summary>حفظ رابط قيد استحقاق الفرع (صف واحد لكل دورة ونوع وفرع).</summary>
    Task SaveRunJournalLinkAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        Guid payrollRunId, Guid branchId, Guid journalEntryId, string postingType,
        CancellationToken ct = default);
    /// <summary>اسم الفرع لعرضه في رسالة التحقق عند إغلاق فترة فرع من فروع الدورة.</summary>
    Task<string?> GetBranchNameAsync(Guid branchId, CancellationToken ct = default);
    /// <summary>فحص مسبق أن الفترة المحاسبية مفتوحة لتاريخ وفرع قبل الترحيل — يرفض برسالة
    /// تحقق مسماة إن كانت مغلقة (البند 3: نفس نمط ترحيل السندات، الوحدة 'ACCOUNTING').</summary>
    Task AssertPeriodOpenAsync(DateOnly date, Guid branchId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollResultDetail>> ListResultDetailsAsync(Guid payrollResultId, CancellationToken ct = default);
    /// <summary>تفاصيل بنود نتائج الدورة كلها دفعة واحدة — لبناء أعمدة
    /// البنود في جدول النتائج (0293) بدل تحميل كل موظف على حدة.</summary>
    Task<IReadOnlyList<PayrollResultDetail>> ListRunResultDetailsAsync(Guid payrollRunId, CancellationToken ct = default);
    Task SaveResultDetailsAsync(Guid payrollRunId, Guid employeeId, IReadOnlyCollection<PayrollResultDetail> details, CancellationToken ct = default);
    Task<bool> UpdateStatusAsync(Guid id, int expectedVersion, string status, CancellationToken ct = default);
    /// <summary>تحديث حالة الدورة داخل اتصال/معاملة خارجية — ليتحد مع عكس القيود أو ترحيلها ذرياً (البند 2).</summary>
    Task<bool> UpdateStatusAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid id,
        int expectedVersion, string status, CancellationToken ct = default);
    Task UpsertResultAsync(PayrollResult result, CancellationToken ct = default);
    /// <summary>حذف نتيجة موظف من الدورة بتفاصيلها (CASCADE) — عند تخطيه أو
    /// فشل حسابه في إعادة الحساب فلا تبقى نتيجته القديمة في الكشف والإجماليات.</summary>
    Task DeleteResultAsync(Guid payrollRunId, Guid employeeId, CancellationToken ct = default);
    Task<Guid> AddPaymentAsync(PayrollPayment payment, CancellationToken ct = default);
    /// <summary>تسجيل دفعة داخل اتصال/معاملة خارجية — ليتحد قيد الصرف مع صف الدفعة في معاملة واحدة (البند 1).</summary>
    Task<Guid> AddPaymentAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        PayrollPayment payment, CancellationToken ct = default);
    /// <summary>ربط قيد الدفعة داخل اتصال/معاملة خارجية (البند 1).</summary>
    Task SaveJournalLinkAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        Guid payrollRunId, Guid employeeId, Guid journalEntryId, string postingType,
        CancellationToken ct = default);
    /// <summary>سرد روابط الاستحقاق المرحّلة للدورة مع حالة قيد كل رابط — لعكسها عند إعادة الفتح (البند 2).</summary>
    Task<IReadOnlyList<PayrollJournalLinkEntry>> ListJournalLinksAsync(Guid payrollRunId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollJournalLinkEntry>> ListJournalLinksAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>تعليم رابط قيد معكوساً بعد عكس قيده — قيمة 'reversed' جديدة في عمود status
    /// (بلا CHECK يقيّد القيم في المخطط — 0121) (البند 2).</summary>
    Task MarkJournalLinkReversedAsync(Guid linkId, CancellationToken ct = default);
    Task MarkJournalLinkReversedAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid linkId, CancellationToken ct = default);
    /// <summary>تثبيت قيد الصرف على صف الدفعة داخل اتصال/معاملة خارجية (البند 1).</summary>
    Task SetPaymentJournalAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        Guid paymentId, Guid journalEntryId, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollRunIssue>> ListIssuesAsync(Guid payrollRunId, CancellationToken ct = default);
    Task AddIssueAsync(PayrollRunIssue issue, CancellationToken ct = default);
    Task ClearIssuesAsync(Guid payrollRunId, CancellationToken ct = default);
    /// <summary>تجاوز ملاحظة بصلاحية وسبب (يُسجَّل مع من تجاوزها).</summary>
    Task<bool> OverrideIssueAsync(Guid issueId, string reason, Guid userId, CancellationToken ct = default);
    /// <summary>حفظ تعليق الملاحظة (0311) — نص فارغ يمسحه.</summary>
    Task<bool> SetIssueCommentAsync(Guid issueId, string? comment, CancellationToken ct = default);
    /// <summary>موافقة على الملاحظة أو إلغاؤها (0311) — تُغلقها مثل التجاوز.</summary>
    Task<bool> SetIssueApprovedAsync(Guid issueId, bool approved, Guid userId, CancellationToken ct = default);
    Task<PayrollResult?> GetResultAsync(Guid payrollRunId, Guid employeeId, CancellationToken ct = default);
    Task<PayrollRunTotals> GetTotalsAsync(Guid payrollRunId, CancellationToken ct = default);

    /// <summary>حارس إعادة الفتح (المشكلة 2): هل توجد تسوية نهائية معتمدة قائمة
    /// لأي موظف من موظفي هذه الدورة؟ مدفوعات التسوية بلا دورة فلا يكفي فحص
    /// مدفوعات الدورة وحدها.</summary>
    Task<bool> HasApprovedSettlementForRunAsync(Guid payrollRunId, CancellationToken ct = default);
    /// <summary>دورة مرحّلة تغطي شهر الإنهاء (المشكلة 4): أحدث دورة بحالة مرحّلة
    /// (posted/partially_paid/paid/closed) يقع تاريخ الإنهاء داخل نطاق مرتبها
    /// ولها نتيجة لهذا الموظف، مع مجموع ما دُفع له فيها؛ null إن لم توجد.</summary>
    Task<PostedRunCover?> FindPostedRunForEmployeeMonthAsync(Guid employeeId,
        DateOnly terminationDate, CancellationToken ct = default);

    /// <summary>سجل تنفيذ الموظف داخل الدورة (بدون مبالغ): حالة/محاولات/كود خطأ/إصدار محرك.</summary>
    Task UpsertRunEmployeeAsync(Guid payrollRunId, Guid employeeId, int runSegment, string status,
        Guid? branchId, decimal? workDays, string? engineVersion, string? errorCode,
        CancellationToken ct = default);
    Task ResetRunEmployeesAsync(Guid payrollRunId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollRunEmployeeState>> ListRunEmployeesAsync(Guid payrollRunId,
        CancellationToken ct = default);
    Task<PayrollRunEmployeeStats> GetRunEmployeeStatsAsync(Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>حفظ مراجعة حالة موظف داخل نفس الدورة (0312) — القيم null لا تُلمس.</summary>
    Task<bool> SetRunEmployeeReviewAsync(Guid payrollRunId, Guid runEmployeeId,
        string? comment, bool? approved, bool? overridden, Guid userId,
        CancellationToken ct = default);

    // ——— الصافي السالب: سلفة مصدرها الدورة (0313) ———
    /// <summary>إنشاء/تحديث سلفة الصافي السالب لهذا الموظف في هذه الدورة (idempotent).</summary>
    Task<Guid> UpsertNegativeNetAdvanceAsync(Guid payrollRunId, Guid employeeId, Guid branchId,
        decimal amount, DateOnly docDate, DateOnly? dueDate, string notes, Guid? userId,
        CancellationToken ct = default);
    /// <summary>سلف الصافي السالب الخاصة بالدورة (أي حالة).</summary>
    Task<IReadOnlyList<NegativeNetAdvanceRow>> ListNegativeNetAdvancesAsync(Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>سرد سلف الصافي السالب داخل اتصال/معاملة خارجية (لترحيلها أو عكسها ذرياً).</summary>
    Task<IReadOnlyList<NegativeNetAdvanceRow>> ListNegativeNetAdvancesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>إلغاء مسودات سلف الصافي السالب للدورة.</summary>
    Task<int> CancelDraftNegativeNetAdvancesAsync(Guid payrollRunId, CancellationToken ct = default);
    /// <summary>إلغاء المسودات داخل اتصال/معاملة خارجية.</summary>
    Task<int> CancelDraftNegativeNetAdvancesAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid payrollRunId, CancellationToken ct = default);
    /// <summary>إلغاء مسودة سلفة واحدة.</summary>
    Task CancelNegativeNetAdvanceAsync(Guid advanceId, CancellationToken ct = default);
    /// <summary>تثبيت السلفة بعد ترحيل قيدها.</summary>
    Task MarkNegativeNetAdvancePostedAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid advanceId, Guid journalEntryId, Guid chargeAccountId, Guid? userId,
        CancellationToken ct = default);
    /// <summary>إلغاء السلف المرحّلة عند عكس الترحيل — يُرجع ما يجب عكس قيده (غير المحصَّل).</summary>
    Task<IReadOnlyList<NegativeNetAdvanceRow>> CancelPostedNegativeNetAdvancesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid payrollRunId,
        CancellationToken ct = default);
}


/// <summary>رابط قيد استحقاق دورة مع حالة قيده — لعكسه عند إعادة الفتح (البند 2).
/// EntryStatus/IsReversed من القيد نفسه: قيد عُكس يدوياً من شاشة القيود يُتخطَّى عكسه
/// ويُعلَّم رابطه معكوساً دون فشل إعادة الفتح (سيناريو 5 من الخطة).</summary>
public sealed record PayrollJournalLinkEntry(
    Guid LinkId,
    Guid JournalEntryId,
    Guid BranchId,
    string PostingType,
    string EntryStatus,
    bool IsReversed);

/// <summary>دورة مرحّلة تغطي شهر الإنهاء مع ما دُفع لموظفها فيها (المشكلة 4).</summary>
public sealed record PostedRunCover(Guid RunId, string Status, decimal NetAmount, decimal PaidTotal);

public sealed partial class PayrollRunRepository : IPayrollRunRepository
{
    private readonly IDbConnectionFactory _factory;

    public PayrollRunRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<Guid> CreateAsync(PayrollRun run, Guid? userId, CancellationToken ct = default)
    {
        ValidateDates(run);
        await using var connection = await _factory.OpenAsync(ct);
        return await CreateAsync(connection, null, run, userId, ct);
    }

    /// <summary>إدراج الدورة داخل اتصال/معاملة خارجية — ليتحد فحص التداخل والإدراج
    /// ذرياً عند الإنشاء (حارس 0260): نفس SQL الإدراج، بلا اتصال جديد.</summary>
    public Task<Guid> CreateAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        PayrollRun run, Guid? userId, CancellationToken ct = default)
    {
        ValidateDates(run);
        return connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_runs
                (id, status, run_type, source_run_id, branch_id, group_id, salary_from, salary_to, variables_from, variables_to, expected_payment_date, cutoff_at, created_by)
            VALUES (@Id, @Status, @RunType, @SourceRunId, @BranchId, @GroupId, @SalaryFrom, @SalaryTo, @VariablesFrom, @VariablesTo, @ExpectedPaymentDate, @CutoffAt, @userId)
            RETURNING id
            """, new { run.Id, run.Status, run.SalaryFrom, run.SalaryTo, run.VariablesFrom,
                run.VariablesTo, run.ExpectedPaymentDate, run.CutoffAt, userId, run.RunType, run.SourceRunId, run.BranchId, run.GroupId }, tx, cancellationToken: ct));
    }

    public Task<Guid?> FindOverlappingRunIdAsync(Guid branchId, Guid? groupId, DateOnly salaryFrom,
        DateOnly salaryTo, Guid? excludeRunId, CancellationToken ct = default) =>
        FindOverlappingAsync(branchId, groupId, salaryFrom, salaryTo, excludeRunId, false, ct);

    /// <summary>حارس تكرار الفترة (0260) داخل اتصال/معاملة خارجية — ليتحد الفحص
    /// والإدراج ذرياً عند الإنشاء: نفس SQL، بلا اتصال جديد.</summary>
    public Task<Guid?> FindOverlappingRunIdAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid branchId, Guid? groupId, DateOnly salaryFrom, DateOnly salaryTo, Guid? excludeRunId,
        CancellationToken ct = default) =>
        FindOverlappingAsync(connection, tx, branchId, groupId, salaryFrom, salaryTo, excludeRunId, false, ct);

    public Task<Guid?> FindOverlappingPostedRunIdAsync(Guid branchId, Guid? groupId, DateOnly salaryFrom,
        DateOnly salaryTo, Guid excludeRunId, CancellationToken ct = default) =>
        FindOverlappingAsync(branchId, groupId, salaryFrom, salaryTo, excludeRunId, true, ct);

    /// <summary>حارس الدفع المزدوج (0260) داخل اتصال/معاملة خارجية — ليُفحص التداخل
    /// بعد القفل الاستشاري داخل معاملة الترحيل نفسها: نفس SQL، بلا اتصال جديد.</summary>
    public Task<Guid?> FindOverlappingPostedRunIdAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid branchId, Guid? groupId, DateOnly salaryFrom, DateOnly salaryTo, Guid excludeRunId,
        CancellationToken ct = default) =>
        FindOverlappingAsync(connection, tx, branchId, groupId, salaryFrom, salaryTo, excludeRunId, true, ct);

    /// <summary>دورة REGULAR واحدة لكل (فرع، مجموعة، فترة): التداخل = تقاطع نطاقي
    /// المرتب. دورة بلا مجموعة تغطي الفرع كله فتتعارض مع أي دورة فيه؛ ومجموعتان
    /// مختلفتان لا تتعارضان. الملغاة لا تُحسب (تُحرَّر الفترة عند الإلغاء)،
    /// ودورات التسوية (ADJUSTMENT) خارج الحارس بطبيعتها.</summary>
    private async Task<Guid?> FindOverlappingAsync(Guid branchId, Guid? groupId, DateOnly salaryFrom,
        DateOnly salaryTo, Guid? excludeRunId, bool postedOnly, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await FindOverlappingAsync(connection, null, branchId, groupId, salaryFrom,
            salaryTo, excludeRunId, postedOnly, ct);
    }

    private static Task<Guid?> FindOverlappingAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Guid branchId, Guid? groupId, DateOnly salaryFrom, DateOnly salaryTo, Guid? excludeRunId,
        bool postedOnly, CancellationToken ct) =>
        connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT r.id
            FROM payroll_runs r
            WHERE r.branch_id = @branchId
              AND r.run_type = 'REGULAR'
              AND r.status <> 'cancelled'
              AND (@postedOnly = false
                   OR r.status IN ('posted', 'partially_paid', 'paid', 'closed'))
              AND r.salary_from <= @salaryTo
              AND r.salary_to >= @salaryFrom
              AND (r.group_id IS NULL OR @groupId::uuid IS NULL OR r.group_id = @groupId::uuid)
              AND (@excludeRunId::uuid IS NULL OR r.id <> @excludeRunId::uuid)
            ORDER BY r.created_at
            LIMIT 1
            """, new { branchId, groupId, salaryFrom, salaryTo, excludeRunId, postedOnly }, tx,
            cancellationToken: ct));

    public async Task<IReadOnlyDictionary<Guid, decimal>> LockPaymentBalancesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = await connection.QueryAsync<PayrollPaymentBalance>(new CommandDefinition("""
            SELECT employee_id AS EmployeeId, net_amount AS NetAmount
            FROM payroll_results
            WHERE payroll_run_id = @payrollRunId
            FOR UPDATE
            """, new { payrollRunId }, tx, cancellationToken: ct));
        return rows.ToDictionary(x => x.EmployeeId, x => x.NetAmount);
    }

    public async Task<IReadOnlyDictionary<Guid, decimal>> SumPaymentsForRunAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = await connection.QueryAsync<PayrollPaymentBalance>(new CommandDefinition("""
            SELECT employee_id AS EmployeeId, SUM(amount) AS NetAmount
            FROM payroll_payments
            WHERE payroll_run_id = @payrollRunId
            GROUP BY employee_id
            """, new { payrollRunId }, tx, cancellationToken: ct));
        return rows.ToDictionary(x => x.EmployeeId, x => x.NetAmount);
    }

    public async Task<PayrollRun?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollRun>(new CommandDefinition("""
            SELECT r.id AS Id, r.status AS Status, r.run_type AS RunType, r.source_run_id AS SourceRunId,
                r.branch_id AS BranchId, r.group_id AS GroupId, b.name_ar AS BranchName, g.name_ar AS GroupName,
                r.salary_from AS SalaryFrom, r.salary_to AS SalaryTo,
                r.variables_from AS VariablesFrom, r.variables_to AS VariablesTo,
                r.expected_payment_date AS ExpectedPaymentDate, r.cutoff_at AS CutoffAt, r.created_by AS CreatedBy, r.version AS Version
            FROM payroll_runs r
            LEFT JOIN branches b ON b.id = r.branch_id
            LEFT JOIN payroll_groups g ON g.id = r.group_id
            WHERE r.id = @id
            """, new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollRun>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollRun>(new CommandDefinition("""
            SELECT r.id AS Id, r.status AS Status, r.run_type AS RunType, r.source_run_id AS SourceRunId,
                r.branch_id AS BranchId, r.group_id AS GroupId, b.name_ar AS BranchName, g.name_ar AS GroupName,
                r.salary_from AS SalaryFrom, r.salary_to AS SalaryTo,
                r.variables_from AS VariablesFrom, r.variables_to AS VariablesTo,
                r.expected_payment_date AS ExpectedPaymentDate, r.cutoff_at AS CutoffAt, r.created_by AS CreatedBy, r.version AS Version
            FROM payroll_runs r
            LEFT JOIN branches b ON b.id = r.branch_id
            LEFT JOIN payroll_groups g ON g.id = r.group_id
            ORDER BY r.salary_to DESC, r.created_at DESC
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<bool> UpdateStatusAsync(Guid id, int expectedVersion, string status,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await UpdateStatusAsync(connection, null, id, expectedVersion, status, ct);
    }

    public async Task<bool> UpdateStatusAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Guid id, int expectedVersion, string status, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_runs SET status = @status, version = version + 1
            WHERE id = @id AND version = @expectedVersion
            """, new { id, expectedVersion, status }, tx, cancellationToken: ct)) == 1;

    private static void ValidateDates(PayrollRun run)
    {
        if (run.SalaryTo < run.SalaryFrom || run.VariablesTo < run.VariablesFrom)
            throw new ArgumentException("Payroll run date ranges are invalid.", nameof(run));
    }
}
