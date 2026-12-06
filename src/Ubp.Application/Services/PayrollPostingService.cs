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
public sealed partial class PayrollPostingService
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

        // حارس العملة الواحدة (المواصفة بند 2): دورة مختلطة العملات تُرحَّل على نفس
        // الحسابات فتخلط مبالغ بعملات مختلفة — رفض صريح قبل أي كتابة.
        PayrollPostingGuards.EnsureSingleCurrency(results);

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
            // حارس الدفع المزدوج (0260 — الحرجة 2) **داخل** المعاملة: قفل استشاري على
            // الفرع يمنع ترحيلين متزامنين لدورتين متداخلتين من اجتياز الفحص معاً —
            // الفحص السابق خارج المعاملة كان سباقاً (فحص ثم كتابة باتصالين منفصلين).
            // الفهرس الفريد الجزئي في 0260 مساواة فقط فلا يمنع التداخل الجزئي.
            // دورة *مرحّلة* أخرى بنفس الفرع/المجموعة على فترة متداخلة تعني أن مرتب
            // الشهر نفسه سبق ترحيله وقابلاً للصرف مرتين. الفحص يغطي قاعدة فيها
            // تكرار تاريخي أُنشئ قبل الفهرس (فلم يُنشأ عليها). دورات بلا فرع
            // (قديمة) بلا فحص كما كان.
            if (run.BranchId is { } runBranch)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "SELECT pg_advisory_xact_lock(hashtext('ubp_payroll_overlap:' || @branchId::text))",
                    new { branchId = runBranch }, tx, cancellationToken: ct));
                var overlappingRun = await _runs.FindOverlappingPostedRunIdAsync(connection, tx,
                    runBranch, run.GroupId, run.SalaryFrom, run.SalaryTo, run.Id, ct);
                if (overlappingRun is { } postedRunId)
                    throw new ValidationAppException("validation.payroll_period_overlap_posted",
                        new Dictionary<string, string> { ["run"] = postedRunId.ToString() });
            }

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

                // الضريبة والخصومات الأخرى بلا احتياطي صامت (المشكلة 7):
                // غياب أي منها فشل صريح برمز التحقق المسمى — لا ترحيل على حساب
                // صافي الموظفين (payroll_payable) ولا خلط للالتزامات. وحصتا
                // التأمينات (موظف + صاحب عمل) على الحساب المربوط الواحد
                // payroll_employer_payable (قرار المستخدم 2026-12-06): حصة
                // الموظف دائن هذا الحساب ومدينها حساب المرتب (داخل مدين
                // الإجمالي) — بلا حساب تأمينات مستقل؛ وحصة صاحب العمل حسابها
                // المربوط غير المضبوط يفشل الترحيل بصوت عالٍ عند وجود حصة فعلية
                // — بلا ترحيل احتياطي على payroll_payable وبلا سند يدوي خارج
                // الدورة. مصروف الحصة وحده يبقى باحتياطيه إلى مصروف الرواتب
                // (مصروف إلى مصروف — ليس التناقض المبلَّغ عنه، والتصحيح الملزم
                // يسمّي حساب الالتزام فقط).
                var taxAccount = NeedAccount(defaults, PostingKeys.PayrollTaxPayable);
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
                AddSigned(deductionsAccount, otherDeductions, "Other deductions payable", credit: true);
                // النسبتان مختلفتان (موظف/صاحب عمل) وكل حصة بسطرها ومبلغها
                // المنفصل — لا دمج في المبالغ؛ الحساب الدائن واحد فقط.
                if (insurance != 0 || employerShare > 0)
                {
                    var employerPayable = NeedAccount(defaults, PostingKeys.PayrollEmployerPayable);
                    AddSigned(employerPayable, insurance, "Social/health insurance payable (employee share)", credit: true);
                    if (employerShare > 0)
                    {
                        var employerExpense = Optional(defaults, PostingKeys.PayrollEmployerExpense) ?? expenseAccount;
                        lines.Add(new() { AccountId = employerExpense, Debit = employerShare, Description = "Employer contributions expense" });
                        lines.Add(new() { AccountId = employerPayable, Credit = employerShare, Description = "Employer contributions payable" });
                    }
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
