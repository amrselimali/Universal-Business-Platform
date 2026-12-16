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
        DateOnly? accrualDate = null, CancellationToken ct = default)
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
        // 0309: قيد استحقاق واحد مجمّع لكل دورة بدل قيد لكل موظف.
        // تاريخ الاستحقاق: آخر يوم في شهر SalaryTo افتراضاً، أو التاريخ الممرَّر من الشاشة.
        // نفس التاريخ يُستخدم في القيد وفي فحص الفترة المفتوحة.
        var entryDate = accrualDate ?? DefaultAccrualDate(run.SalaryTo);

        var toPost = results.Where(x => x.GrossAmount != 0 || x.NetAmount != 0).ToList();
        var employeesById = new Dictionary<Guid, Employee>();
        foreach (var result in toPost)
        {
            employeesById[result.EmployeeId] = await _employees.GetAsync(result.EmployeeId, ct)
                ?? throw new InvalidOperationException($"Employee '{result.EmployeeId}' was not found.");
        }

        // فحص مسبق (طفيفة 8): موظف بلا فرع يُرفض بصوت عالٍ قبل الحلقة بقائمة
        // أكواد الموظفين، بدل فشل ترحيل الدورة كلها متأخراً داخل الحلقة.
        // (النتائج الصفرية لا ينشأ لها قيد أصلاً فلا تمنع الترحيل — كفحص الفترة أدناه.)
        var branchless = employeesById.Values.Where(e => !e.BranchId.HasValue).ToList();
        if (branchless.Count > 0)
            throw new InvalidOperationException(
                "Payroll posting requires a branch for employees: " +
                string.Join(", ", branchless.Select(e => e.Code)));

        // فرع القيد الواحد: فرع الدورة، وإلا الفرع الوحيد لموظفيها (دورة قديمة بلا فرع).
        // دورة تخلط فروعاً لا تُجمَّع في قيد واحد — يُرفض الترحيل صراحةً بدل نقل مبالغ
        // بين الفروع في تقارير الفروع.
        Guid? accrualBranch = null;
        if (toPost.Count > 0)
        {
            var employeeBranches = employeesById.Values.Select(e => e.BranchId!.Value)
                .Distinct().ToList();
            accrualBranch = run.BranchId
                ?? (employeeBranches.Count == 1 ? employeeBranches[0] : (Guid?)null);
            if (accrualBranch is null)
                throw new ValidationAppException("validation.payroll_accrual_branch_required");
            if (employeeBranches.Any(branch => branch != accrualBranch))
                throw new ValidationAppException("validation.payroll_accrual_multi_branch",
                    new Dictionary<string, string>
                    {
                        ["branch"] = accrualBranch.Value.ToString(),
                        ["branches"] = string.Join(",", employeeBranches)
                    });
            await _runs.AssertPeriodOpenAsync(entryDate, accrualBranch.Value, ct);
        }

        // الترحيل الذري (البند 2): معاملة واحدة باتصال واحد للدورة كلها — إنشاء القيد
        // المجمّع وترحيله وحفظ رابطه، ثم ترحيل تسويات «ضمن المرتب»، ثم تحديث حالة
        // الدورة إلى Posted، ثم Commit مرة واحدة.
        var count = 0;
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // حارس الدفع المزدوج (0260 — الحرجة 2) **داخل** المعاملة: قفل استشاري على
            // الفرع يمنع ترحيلين متزامنين لدورتين متداخلتين من اجتياز الفحص معاً.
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

            // حماية التكرار: رابط استحقاق الدورة موجود ⇒ القيد أُنشئ وترحّل بالفعل.
            var existingLink = await _runs.GetRunJournalLinkAsync(runId, AccrualPostingType, ct);
            if (existingLink?.JournalEntryId is not null)
            {
                count = 0;
            }
            else if (accrualBranch is { } branchId && toPost.Count > 0)
            {
                // المبالغ نفسها ونفس الحسابات، مجمّعة لكل حساب وجهة (مدين/دائن).
                var totals = new Dictionary<(Guid Account, string Description, bool Debit), decimal>();
                void AddSigned(Guid account, decimal amount, string description, bool credit)
                {
                    if (amount == 0) return;
                    var asCredit = credit ? amount > 0 : amount < 0;
                    var key = (account, description, !asCredit);
                    totals[key] = totals.GetValueOrDefault(key) + Math.Abs(amount);
                }

                // حسابات الضريبة والخصومات: تُحلّ مرة واحدة للقيد الواحد (كانت لكل موظف).
                var taxAccount = NeedAccount(defaults, PostingKeys.PayrollTaxPayable);
                var deductionsAccount = NeedAccount(defaults, PostingKeys.PayrollDeductionsPayable);

                foreach (var result in toPost)
                {
                    var details = await _runs.ListResultDetailsAsync(result.Id, ct);
                    decimal AmountOf(params string[] codes) => details
                        .Where(d => codes.Contains(d.ItemCode, StringComparer.OrdinalIgnoreCase))
                        .Sum(d => d.Amount);

                    var tax = AmountOf("INCOME_TAX");
                    var insurance = AmountOf("SOCIAL_INSURANCE_EMPLOYEE", "HEALTH_INSURANCE_EMPLOYEE");
                    var employerCost = AmountOf("EMPLOYER_COST");
                    var otherDeductions = result.GrossAmount - result.NetAmount - tax - insurance;
                    var employerShare = Math.Max(0, employerCost - result.GrossAmount);

                    AddSigned(expenseAccount, result.GrossAmount, "Payroll salary expense", credit: false);
                    AddSigned(payableAccount, result.NetAmount, "Payroll net payable", credit: true);
                    AddSigned(taxAccount, tax, "Income tax payable", credit: true);
                    AddSigned(deductionsAccount, otherDeductions, "Other deductions payable", credit: true);
                    if (insurance != 0 || employerShare > 0)
                    {
                        var employerPayable = NeedAccount(defaults, PostingKeys.PayrollEmployerPayable);
                        AddSigned(employerPayable, insurance,
                            "Social/health insurance payable (employee share)", credit: true);
                        if (employerShare > 0)
                        {
                            var employerExpense = Optional(defaults, PostingKeys.PayrollEmployerExpense)
                                ?? expenseAccount;
                            AddSigned(employerExpense, employerShare,
                                "Employer contributions expense", credit: false);
                            AddSigned(employerPayable, employerShare,
                                "Employer contributions payable", credit: true);
                        }
                    }
                }

                var lines = totals.Where(pair => pair.Value != 0)
                    .Select(pair => new JournalEntryLineInput
                    {
                        AccountId = pair.Key.Account,
                        Debit = pair.Key.Debit ? pair.Value : 0,
                        Credit = pair.Key.Debit ? 0 : pair.Value,
                        Description = pair.Key.Description
                    }).ToList();

                if (lines.Count > 0)
                {
                    // إعادة الترحيل بعد العكس: القيد الأصلي يبقى في الفهرس الفريد
                    // (source_type, source_id) رغم عكسه، فيُشتق source_id جديد حتمياً
                    // من معرّف القيد المعكوس السابق — حماية التكرار تبقى قائمة.
                    var reversed = await _runs.GetReversedRunJournalLinkAsync(runId,
                        AccrualPostingType, ct);
                    var sourceId = reversed?.JournalEntryId is { } previousEntryId
                        ? AccrualSourceId(runId, previousEntryId)
                        : AccrualSourceId(runId);

                    var entryId = Guid.NewGuid();
                    await _entries.CreateDraftAsync(connection, tx, entryId, new JournalEntryInput
                    {
                        JournalId = journal.Id,
                        BranchId = branchId,
                        EntryDate = entryDate.ToDateTime(TimeOnly.MinValue),
                        Reference = $"PAYROLL-{runId:N}",
                        Description = $"Payroll accrual {run.SalaryFrom:yyyy-MM-dd} - " +
                            $"{run.SalaryTo:yyyy-MM-dd}",
                        Lines = lines
                    }, userId, EntrySources.Payroll, sourceId, ct);
                    await _posting.PostAsync(connection, tx, entryId, userId, ct);
                    await _runs.SaveRunJournalLinkAsync(connection, tx, runId, entryId,
                        AccrualPostingType, ct);
                    count = 1;
                }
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
