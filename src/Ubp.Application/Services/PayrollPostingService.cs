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
        // 0309: قيد استحقاق واحد مجمّع لكل فرع داخل الدورة بدل قيد لكل موظف.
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

        // 0309: قيد استحقاق واحد لكل فرع داخل الدورة. التجميع على فرع الموظف
        // (نفس فرع قيد الموظف قبل 0309)، لأن 0306 يفرض فرع السطر = فرع الرأس،
        // فلا يصلح قيد واحد لعدة فروع. الموظف بلا فرع رُفض أعلاه.
        var byBranch = toPost
            .GroupBy(result => employeesById[result.EmployeeId].BranchId!.Value)
            .OrderBy(group => group.Key)
            .ToList();

        // فحص الفترة المفتوحة لكل فرع قبل أي كتابة: فرع واحد مقفول يرفض الترحيل كله
        // برسالة تحدد الفرع وفترته.
        foreach (var group in byBranch)
        {
            try
            {
                await _runs.AssertPeriodOpenAsync(entryDate, group.Key, ct);
            }
            catch (ValidationAppException ex) when (ex.Code == "validation.payroll_period_closed")
            {
                throw new ValidationAppException("validation.payroll_period_closed_branch",
                    new Dictionary<string, string>
                    {
                        ["period"] = ex.Args.GetValueOrDefault("period") ?? "",
                        ["branch"] = await _runs.GetBranchNameAsync(group.Key, ct)
                            ?? group.Key.ToString()
                    });
            }
        }

        // الترحيل الذري (البند 2): معاملة واحدة باتصال واحد للدورة كلها — إنشاء قيد
        // كل فرع وترحيله وحفظ رابطه، ثم ترحيل تسويات «ضمن المرتب»، ثم تحديث حالة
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

            // قيد استحقاق واحد لكل فرع: حماية التكرار لكل فرع على حِدة، فلا
            // يُنشأ قيدان لنفس الفرع، ولا يُمنع فرع آخر من قيده.
            foreach (var group in byBranch)
            {
                if (await PostBranchAccrualAsync(connection, tx, run, journal.Id, defaults,
                        group.Key, group.ToList(), entryDate, userId, ct))
                    count++;
            }

            // سلف الصافي السالب (0313): قيد مدين حساب سلف الموظفين / دائن المستحقات
            // لكل سلفة، فيمسح المدين الذي تركه الصافي السالب في قيد الاستحقاق.
            count += await PostNegativeNetAdvancesAsync(connection, tx, run, journal.Id,
                defaults, entryDate, userId, ct);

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
