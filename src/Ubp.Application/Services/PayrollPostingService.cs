using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>Creates and posts payroll journal entries, idempotently per run and employee.</summary>
public sealed class PayrollPostingService
{
    private readonly IPayrollRunRepository _runs;
    private readonly IEmployeeRepository _employees;
    private readonly IJournalRepository _journals;
    private readonly IJournalEntryRepository _entries;
    private readonly IJournalPostingRepository _posting;
    private readonly IAccountingSettingsRepository _settings;
    private readonly IEmployeeAdvanceRepository _settlements;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly IDbConnectionFactory _factory;

    public PayrollPostingService(IPayrollRunRepository runs, IEmployeeRepository employees,
        IJournalRepository journals, IJournalEntryRepository entries,
        IJournalPostingRepository posting, IAccountingSettingsRepository settings,
        IEmployeeAdvanceRepository settlements, PermissionService permissions,
        PayrollAuditWriter audit, IDbConnectionFactory factory)
    {
        _runs = runs;
        _employees = employees;
        _journals = journals;
        _entries = entries;
        _posting = posting;
        _settings = settings;
        _settlements = settlements;
        _permissions = permissions;
        _audit = audit;
        _factory = factory;
    }

    public async Task<int> PostRunAsync(Guid runId, Guid userId, ActorContext? actor = null,
        CancellationToken ct = default)
    {
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (actor is not null &&
            !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Post, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PayrollPosting, ActionCodes.Post, ct))
            throw new ForbiddenException();
        if (run.Status != PayrollRunStatuses.Approved)
            throw new InvalidOperationException("Only approved payroll runs can be posted.");

        var issues = await _runs.ListIssuesAsync(runId, ct);
        if (issues.Any(x => PayrollRunWorkflow.IsBlocker(x.Severity) && !x.IsOverridden))
            throw new InvalidOperationException("PAYROLL_RUN_HAS_BLOCKING_ISSUES");

        var journal = await _journals.GetByCodeAsync("GEN", ct)
            ?? throw new InvalidOperationException("The general journal is not configured.");
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value, StringComparer.OrdinalIgnoreCase);
        var expenseAccount = NeedAccount(defaults, PostingKeys.PayrollSalaryExpense);
        var payableAccount = NeedAccount(defaults, PostingKeys.PayrollPayable);
        var results = await _runs.ListResultsAsync(runId, ct);

        // فحص الفترة المغلقة قبل إنشاء أي قيد (البند 3): لكل فرع مميز بين موظفي الدورة
        // الذين سينشأ لهم قيد، فحص أن SalaryTo داخل فترة مفتوحة — وأي فشل يرفض الترحيل
        // كاملاً برسالة تحقق مسماة قبل أي كتابة. الفروع هنا هي فروع القيود الفعلية
        // (النتائج غير الصفرية فقط — النتيجة الصفرية لا ينشأ لها قيد أصلاً فلا تمنع الترحيل).
        var toPost = results.Where(x => x.GrossAmount != 0 || x.NetAmount != 0).ToList();
        var employeesById = new Dictionary<Guid, Employee>();
        foreach (var result in toPost)
        {
            employeesById[result.EmployeeId] = await _employees.GetAsync(result.EmployeeId, ct)
                ?? throw new InvalidOperationException($"Employee '{result.EmployeeId}' was not found.");
        }

        // فحص مسبق (طفيفة 8): موظف بلا فرع يُرفض بصوت عالٍ قبل الحلقة بقائمة
        // أكواد الموظفين، بدل فشل ترحيل الدورة كلها متأخراً داخل الحلقة.
        // (النتائج الصفرية لا ينشأ لها قيد أصلاً فلا تمنع الترحيل — كفحص الفترة أعلاه.)
        var branchless = employeesById.Values.Where(e => !e.BranchId.HasValue).ToList();
        if (branchless.Count > 0)
            throw new InvalidOperationException(
                "Payroll posting requires a branch for employees: " +
                string.Join(", ", branchless.Select(e => e.Code)));
        foreach (var branchId in employeesById.Values
            .Where(e => e.BranchId.HasValue)
            .Select(e => e.BranchId!.Value)
            .Distinct())
            await _runs.AssertPeriodOpenAsync(run.SalaryTo, branchId, ct);

        // الترحيل الذري (البند 2): معاملة واحدة باتصال واحد للدورة كلها — إنشاء كل قيد
        // مسودة + ترحيله + حفظ رابطه، ثم ترحيل تسويات «ضمن المرتب»، ثم تحديث حالة
        // الدورة إلى Posted، ثم Commit مرة واحدة. أي فشل يتراجع بكل شيء: لا قيود
        // مرحّلة ولا روابط ولا حالة Posted — وتُعاد المحاولة من جديد نظيفة.
        var count = 0;
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            foreach (var result in toPost)
            {
                var employee = employeesById[result.EmployeeId];

                var existing = await _runs.GetJournalLinkAsync(runId, result.EmployeeId, ct);
                if (existing?.JournalEntryId is not null) continue;

                // إعادة الترحيل بعد العكس (إصلاح أ): القيد الأصلي باقٍ بحالته posted
                // رغم is_reversed=true فيبقى في الفهرس الفريد، فإعادة إنشاء قيد بنفس
                // source_id الحتمي تصطدم به. يُشتق source_id جديد حتمياً من معرّف القيد
                // المعكوس السابق (رابط reversed) — فيبقى الترحيل المكرر المتزامن
                // محظوراً بالفهرس نفسه، وكل دورة إعادة ترحيل لها source_id مميز.
                var reversed = await _runs.GetReversedJournalLinkAsync(runId, result.EmployeeId, ct);
                var sourceId = reversed?.JournalEntryId is { } prevEntryId
                    ? PostingSourceId(runId, result.EmployeeId, prevEntryId)
                    : PostingSourceId(runId, result.EmployeeId);

                var details = await _runs.ListResultDetailsAsync(result.Id, ct);
                decimal AmountOf(params string[] codes) => details
                    .Where(d => codes.Contains(d.ItemCode, StringComparer.OrdinalIgnoreCase))
                    .Sum(d => d.Amount);

                var tax = AmountOf("INCOME_TAX");
                var insurance = AmountOf("SOCIAL_INSURANCE_EMPLOYEE", "HEALTH_INSURANCE_EMPLOYEE");
                var employerCost = AmountOf("EMPLOYER_COST");
                var otherDeductions = result.GrossAmount - result.NetAmount - tax - insurance;
                var employerShare = Math.Max(0, employerCost - result.GrossAmount);

                // الضريبة والتأمين والخصومات الأخرى بلا احتياطي صامت (المشكلة 7):
                // غياب أي منها فشل صريح برمز التحقق المسمى — لا ترحيل على حساب
                // صافي الموظفين (payroll_payable) ولا خلط للالتزامات. كذلك حصة
                // صاحب العمل (قرار ملزم): حسابها المربوط payroll_employer_payable
                // غير المضبوط يفشل الترحيل بصوت عالٍ عند وجود حصة فعلاً — بلا
                // ترحيل احتياطي على payroll_payable وبلا سند يدوي خارج الدورة،
                // وإلا نتجت دورة مرحّلة لا يمكن دفعها أبداً (الدفع يطلب الحساب
                // المربوط نفسه). مصروف الحصة وحده يبقى باحتياطيه إلى مصروف
                // الرواتب (مصروف إلى مصروف — ليس التناقض المبلَّغ عنه، والتصحيح
                // الملزم يسمّي حساب الالتزام فقط).
                var taxAccount = NeedAccount(defaults, PostingKeys.PayrollTaxPayable);
                var insuranceAccount = NeedAccount(defaults, PostingKeys.PayrollInsurancePayable);
                var deductionsAccount = NeedAccount(defaults, PostingKeys.PayrollDeductionsPayable);

                // الأسطر بالإشارة: الصافي السالب (دورة تسوية استقطاعات فقط) يصبح مديناً على حساب المستحق،
                // فيبقى القيد متوازناً دون اختراع مبالغ أو قلب للحسابات.
                var lines = new List<JournalEntryLineInput>();
                void AddSigned(Guid account, decimal amount, string description, bool credit)
                {
                    if (amount == 0) return;
                    var asCredit = credit ? amount > 0 : amount < 0;
                    lines.Add(new JournalEntryLineInput
                    {
                        AccountId = account,
                        Debit = asCredit ? 0 : Math.Abs(amount),
                        Credit = asCredit ? Math.Abs(amount) : 0,
                        Description = description
                    });
                }

                AddSigned(expenseAccount, result.GrossAmount, "Payroll salary expense", credit: false);
                AddSigned(payableAccount, result.NetAmount, "Payroll net payable", credit: true);
                AddSigned(taxAccount, tax, "Income tax payable", credit: true);
                AddSigned(insuranceAccount, insurance, "Social/health insurance payable", credit: true);
                AddSigned(deductionsAccount, otherDeductions, "Other deductions payable", credit: true);
                if (employerShare > 0)
                {
                    var employerExpense = Optional(defaults, PostingKeys.PayrollEmployerExpense) ?? expenseAccount;
                    // حساب الالتزام المربوط فقط — بلا احتياطي على payroll_payable
                    // (قرار ملزم): غيابه مع حصة فعلية فشل صريح برمز التحقق المسمى.
                    var employerPayable = NeedAccount(defaults, PostingKeys.PayrollEmployerPayable);
                    lines.Add(new() { AccountId = employerExpense, Debit = employerShare, Description = "Employer contributions expense" });
                    lines.Add(new() { AccountId = employerPayable, Credit = employerShare, Description = "Employer contributions payable" });
                }

                var entryId = Guid.NewGuid();
                await _entries.CreateDraftAsync(connection, tx, entryId, new JournalEntryInput
                {
                    JournalId = journal.Id,
                    BranchId = employee.BranchId.Value,
                    EntryDate = run.SalaryTo.ToDateTime(TimeOnly.MinValue),
                    Reference = $"PAYROLL-{runId:N}",
                    Description = $"Payroll {run.SalaryFrom:yyyy-MM-dd} - {run.SalaryTo:yyyy-MM-dd} / {result.EmployeeId}",
                    Lines = lines
                }, userId, EntrySources.Payroll, sourceId, ct);
                await _posting.PostAsync(connection, tx, entryId, userId, ct);
                await _runs.SaveJournalLinkAsync(connection, tx, runId, result.EmployeeId, entryId, "accrual", ct);
                count++;
            }

            // ترحيل تسويات السلف/العجز المسجَّلة «ضمن المرتب» والمرتبطة بهذه الدورة:
            // لا يُنشأ قيدها إلا الآن، على حساب بند المرتب المختار وطبيعته — 0236.
            await _settlements.PostPendingPayrollSettlementsAsync(connection, tx, runId, userId, ct);
            if (!await _runs.UpdateStatusAsync(connection, tx, runId, run.Version, PayrollRunStatuses.Posted, ct))
                throw new InvalidOperationException("The payroll run was changed by another user.");
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "POST",
                new { status = PayrollRunStatuses.Approved },
                new { status = PayrollRunStatuses.Posted, entries = count }, ct);
        return count;
    }

    /// <summary>
    /// عكس ترحيل الدورة عند إعادة الفتح (البند 2) — يُستدعى من ReopenAsync قبل تغيير
    /// الحالة، ويغيّر الحالة إلى Calculated في نفس المعاملة: (أ) عكس كل قيود الاستحقاق
    /// المرحّلة وتعليم روابطها 'reversed'؛ (ب) عكس قيود تسويات «ضمن المرتب» واستهلاك
    /// المحرك (origin='engine') وإعادة journal_entry_id إلى NULL ليعيد الترحيل إنشاءها؛
    /// (ج) قيد سبق عكسه يدوياً من شاشة القيود يُتخطَّى عكسه ويُعلَّم رابطه دون فشل؛
    /// (د) قيد مسودة لم يُرحَّل أصلاً يُلغى (cancelled) داخل المعاملة بدل تركه يتيماً
    /// بلا رابط (طفيفة 3) — فيتحرر source_id من الفهرس الفريد أيضاً.
    /// فحص الفترة المغلقة لتاريخ العكس يتم داخل المعاملة نفسها على اتصالها قبل أي
    /// عكس (طفيفة 4)، فيرى إغلاقاً أُقرّ بعد السرد وقبل العكس؛ والتريجر احتياطي
    /// عند الترحيل. تاريخ قيد العكس: اليوم (القرار 2). يُرجع عدد القيود المعكوسة فعلاً.
    /// </summary>
    public async Task<int> ReopenPostingAsync(Guid runId, int expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var reversalDate = DateTime.Today;
        await using var connection = await _factory.OpenAsync(ct);

        // السرد قبل فتح المعاملة (قراءة فقط، بلا كتابة): روابط الاستحقاق وقيود
        // تسويات «ضمن المرتب» المرتبطة بالدورة، وفروعها لفحص الفترة.
        var links = await _runs.ListJournalLinksAsync(connection, null, runId, ct);
        var settlements = await _settlements.ListPostedPayrollSettlementEntriesAsync(
            connection, null, runId, ct);
        var branches = links.Select(l => l.BranchId)
            .Concat(settlements.Select(s => s.BranchId)).Distinct().ToList();

        var reversed = 0;
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // فحص الفترة المغلقة داخل المعاملة (طفيفة 4): على اتصال المعاملة نفسه
            // قبل أي عكس — قيد العكس يُرحَّل فوراً بتاريخ اليوم، ففترة اليوم
            // المغلقة تُرفض برسالة تحقق مسماة قبل أي كتابة.
            foreach (var branchId in branches)
                await AssertPeriodOpenInTxAsync(connection, tx,
                    DateOnly.FromDateTime(reversalDate), branchId, ct);

            foreach (var link in links)
            {
                // قيد غير مرحّل أو معكوس من قبل (يدوياً من شاشة القيود): يُتخطَّى عكسه
                // ويُعلَّم رابطه معكوساً — إعادة الفتح لا تفشل (سيناريو 5).
                if (link.EntryStatus == EntryStatuses.Posted && !link.IsReversed)
                {
                    await _posting.ReverseAsync(connection, tx, link.JournalEntryId, userId,
                        reversalDate, ct);
                    reversed++;
                }
                else if (link.EntryStatus == EntryStatuses.Draft)
                {
                    // قيد مسودة لم يُرحَّل: يُلغى داخل المعاملة بدل تركه يتيماً بلا
                    // رابط بعد تعليم الرابط معكوساً (طفيفة 3).
                    await CancelDraftEntryInTxAsync(connection, tx, link.JournalEntryId,
                        userId, ct);
                }
                await _runs.MarkJournalLinkReversedAsync(connection, tx, link.LinkId, ct);
            }

            foreach (var settlement in settlements)
            {
                if (settlement.EntryStatus == EntryStatuses.Posted && !settlement.IsReversed)
                {
                    await _posting.ReverseAsync(connection, tx, settlement.JournalEntryId,
                        userId, reversalDate, ct);
                    reversed++;
                }
                else if (settlement.EntryStatus == EntryStatuses.Draft)
                {
                    // قيد تسوية مسودة لم يُرحَّل: يُلغى داخل المعاملة قبل فكّ
                    // رابطه (طفيفة 3) — وإلا بقي يتيماً للأبد.
                    await CancelDraftEntryInTxAsync(connection, tx, settlement.JournalEntryId,
                        userId, ct);
                }
                // تحديث لا حذف: الصف نفسه يبقى ويُحدَّث بـ upsert عند إعادة الحساب.
                await _settlements.ClearSettlementJournalAsync(connection, tx,
                    settlement.SettlementId, ct);
            }

            if (!await _runs.UpdateStatusAsync(connection, tx, runId, expectedVersion,
                    PayrollRunStatuses.Calculated, ct))
                throw new ConflictException("payroll.run.version_conflict");
            await tx.CommitAsync(ct);
            return reversed;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// فحص الفترة المغلقة على اتصال/معاملة خارجية — مرآة
    /// <c>PayrollRunRepository.AssertPeriodOpenAsync</c> (نفس الدالة ونفس ترجمة
    /// الخطأ) لكن على اتصال المعاملة نفسها، فيكون الفحص داخل المعاملة لا قبلها.
    /// </summary>
    private static async Task AssertPeriodOpenInTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, DateOnly date, Guid branchId, CancellationToken ct)
    {
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_assert_period_open(@date::date, @branchId, 'ACCOUNTING')",
                new { date, branchId }, tx, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.MessageText.StartsWith("PERIOD_CLOSED",
            StringComparison.Ordinal))
        {
            var period = ex.MessageText.Split(':', 2).ElementAtOrDefault(1)?.Trim() ?? "";
            throw new ValidationAppException("validation.payroll_period_closed",
                new Dictionary<string, string> { ["period"] = period });
        }
    }

    /// <summary>
    /// إلغاء قيد مسودة داخل المعاملة نفسها — مرآة
    /// <c>JournalEntryRepository.CancelAsync</c> (نفس الشرط: مسودة فقط) بلا
    /// اتصال مستقل، فيتحد الإلغاء مع عكس الدورة ذرياً.
    /// </summary>
    private static async Task CancelDraftEntryInTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, Guid userId, CancellationToken ct) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE journal_entries SET status = 'cancelled', updated_by = @userId
            WHERE id = @entryId AND status = 'draft'
            """, new { entryId, userId }, tx, cancellationToken: ct));

    /// <summary>معرّف مصدر قيد الدورة: حتمي وفريد لكل (دورة، موظف) — MD5 من بايتات
    /// معرّفي الدورة والموظف. الفهرس الفريد (source_type, source_id) يمنع ترحيل
    /// دورتين لنفس الموظف بنفس source_id، فلا يصح تمرير EmployeeId وحده هنا.</summary>
    private static Guid PostingSourceId(Guid runId, Guid employeeId)
    {
        var bytes = new byte[32];
        runId.ToByteArray().CopyTo(bytes, 0);
        employeeId.ToByteArray().CopyTo(bytes, 16);
        return new Guid(MD5.HashData(bytes));
    }

    /// <summary>معرّف مصدر قيد إعادة الترحيل بعد العكس: MD5 من بايتات معرّفي الدورة
    /// والموظف ومعرّف القيد المعكوس السابق — حتمي ومميز لكل دورة إعادة ترحيل،
    /// فيتعاقب الاشتقاق مع كل إعادة فتح (الرابط يُحدَّث بالقيد الجديد عند كل ترحيل).</summary>
    private static Guid PostingSourceId(Guid runId, Guid employeeId, Guid previousEntryId)
    {
        var bytes = new byte[48];
        runId.ToByteArray().CopyTo(bytes, 0);
        employeeId.ToByteArray().CopyTo(bytes, 16);
        previousEntryId.ToByteArray().CopyTo(bytes, 32);
        return new Guid(MD5.HashData(bytes));
    }

    /// <summary>
    /// حساب ترحيل مطلوب بلا احتياطي صامت (المشكلة 7): غيابه فشل صريح برمز التحقق
    /// المسمى <c>validation.posting_account_missing</c> — نفس رمز مسار الصرف،
    /// فيرفض الترحيل قبل إنشاء أي قيد بدل خلط الالتزامات على حساب آخر.
    /// يُستخدم لكل حسابات الترحيل المطلوبة في هذا المسار (مصروف وصافي وضريبة
    /// وتأمينات وخصومات وحصة صاحب العمل) — رمز واحد موحد.
    /// </summary>
    private static Guid NeedAccount(IReadOnlyDictionary<string, Guid> defaults, string key) =>
        defaults.TryGetValue(key, out var id)
            ? id
            : throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = "payroll" });

    /// <summary>حساب اختياري: يُستخدم للتفصيل إن كان مضبوطاً، وإلا يرجع للحساب الافتراضي.</summary>
    private static Guid? Optional(IReadOnlyDictionary<string, Guid> defaults, string key) =>
        defaults.TryGetValue(key, out var id) ? id : null;
}
