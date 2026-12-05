using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// إدارة دورة المرتبات: الإنشاء وتغيير الحالات، مع فحص صلاحيات على الخادم
/// وفصل مهام (منشئ الدورة لا يعتمدها) وتسجيل تدقيق لكل تغيير حالة.
/// </summary>
public sealed class PayrollRunService
{
    private readonly IPayrollRunRepository _repository;
    private readonly PayrollRunWorkflow _workflow;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly IEmployeeRepository _employees;
    private readonly IAccountingSettingsRepository _settings;
    private readonly ITreasuryRepository _treasuries;
    private readonly IPayrollPaymentPostingRepository _paymentPosting;
    private readonly PayrollPostingService _posting;
    private readonly IDbConnectionFactory _factory;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly IBranchRepository _branches;

    public PayrollRunService(IPayrollRunRepository repository, PayrollRunWorkflow workflow,
        PermissionService permissions, PayrollAuditWriter audit,
        IEmployeeRepository employees, IAccountingSettingsRepository settings,
        ITreasuryRepository treasuries, IPayrollPaymentPostingRepository paymentPosting,
        PayrollPostingService posting, IDbConnectionFactory factory,
        IPayrollConfigurationRepository configuration, IBranchRepository branches)
    {
        _repository = repository;
        _workflow = workflow;
        _permissions = permissions;
        _audit = audit;
        _employees = employees;
        _settings = settings;
        _treasuries = treasuries;
        _paymentPosting = paymentPosting;
        _posting = posting;
        _factory = factory;
        _configuration = configuration;
        _branches = branches;
    }

    /// <summary>إنشاء دورة بلا سياق مستخدم (مسارات داخلية) — بلا فحص نطاق فرع.</summary>
    public Task<Guid> CreateAsync(PayrollRun run, Guid? userId, CancellationToken ct = default)
    {
        run.CreatedBy ??= userId;
        return CreateAsync(run, (ActorContext?)null, ct);
    }

    /// <summary>
    /// إنشاء دورة (البند 7): الفرع إلزامي وضمن نطاق المستخدم (وإلا Forbidden)،
    /// والمجموعة — إن حُددت — موجودة، وتاريخ الدفع المتوقع — إن حُدد — لا يكون
    /// قبل نهاية المرتب (SalaryTo). الدورات القديمة (BranchId = NULL) لا تُمس.
    /// </summary>
    public async Task<Guid> CreateAsync(PayrollRun run, ActorContext? actor, CancellationToken ct = default)
    {
        if (run.SalaryTo < run.SalaryFrom || run.VariablesTo < run.VariablesFrom)
            throw new ValidationAppException("validation.payroll_dates_invalid");
        if (!PayrollRunTypes.IsValid(run.RunType))
            throw new ValidationAppException("validation.payroll_run_type_invalid");
        run.RunType = PayrollRunTypes.Normalize(run.RunType);
        if (run.SourceRunId == run.Id)
            throw new ValidationAppException("validation.payroll_run_source_invalid");
        if (run.BranchId is null)
            throw new ValidationAppException("validation.payroll_run_branch_required");
        if (await _branches.GetAsync(run.BranchId.Value, ct) is null)
            throw new ValidationAppException("validation.payroll_run_branch_invalid");
        if (actor is not null)
            BranchScope.Ensure(actor, run.BranchId.Value);
        if (run.GroupId is { } groupId &&
            (await _configuration.ListGroupsAsync(ct)).All(g => g.Id != groupId))
            throw new ValidationAppException("validation.payroll_run_group_invalid");
        if (run.ExpectedPaymentDate is { } expected && expected < run.SalaryTo)
            throw new ValidationAppException("validation.payroll_expected_payment_before_salary_to");
        run.CreatedBy ??= actor?.UserId;
        return await _repository.CreateAsync(run, run.CreatedBy, ct);
    }

    public Task<IReadOnlyList<PayrollRun>> ListAsync(CancellationToken ct = default) =>
        _repository.ListAsync(ct);

    public Task<PayrollRun?> GetAsync(Guid id, CancellationToken ct = default) =>
        _repository.GetAsync(id, ct);

    public Task<IReadOnlyList<PayrollResult>> ListResultsAsync(Guid payrollRunId, CancellationToken ct = default) =>
        _repository.ListResultsAsync(payrollRunId, ct);

    public Task<IReadOnlyList<PayrollPayment>> ListPaymentsAsync(Guid payrollRunId, CancellationToken ct = default) =>
        _repository.ListPaymentsAsync(payrollRunId, ct);

    public Task<IReadOnlyList<PayrollResultDetail>> ListResultDetailsAsync(Guid payrollResultId,
        CancellationToken ct = default) => _repository.ListResultDetailsAsync(payrollResultId, ct);

    public Task<IReadOnlyList<PayrollRunIssue>> ListIssuesAsync(Guid payrollRunId,
        CancellationToken ct = default) => _repository.ListIssuesAsync(payrollRunId, ct);

    public Task<PayrollRunTotals> GetTotalsAsync(Guid payrollRunId, CancellationToken ct = default) =>
        _repository.GetTotalsAsync(payrollRunId, ct);

    /// <summary>سجل تنفيذ الموظفين داخل الدورة (حالة/محاولات) — لا يحتوي مبالغ.</summary>
    public Task<IReadOnlyList<PayrollRunEmployeeState>> ListRunEmployeesAsync(Guid payrollRunId,
        CancellationToken ct = default) => _repository.ListRunEmployeesAsync(payrollRunId, ct);

    public Task<PayrollRunEmployeeStats> GetRunEmployeeStatsAsync(Guid payrollRunId,
        CancellationToken ct = default) => _repository.GetRunEmployeeStatsAsync(payrollRunId, ct);

    public async Task<PayrollRun> TransitionAsync(Guid id, int expectedVersion, string targetStatus,
        IReadOnlyCollection<PayrollRunIssue>? issues = null, ActorContext? actor = null,
        bool overrideBlockingIssues = false, string? overrideReason = null, string? reason = null,
        CancellationToken ct = default)
    {
        var current = await _repository.GetAsync(id, ct)
            ?? throw new KeyNotFoundException($"Payroll run '{id}' was not found.");
        if (current.Version != expectedVersion)
            throw new ConflictException("payroll.run.version_conflict");

        // طفيفة 6 (دفاع بالعمق): لا عودة من Posted إلى Calculated عبر الانتقال
        // العام — العودة الوحيدة هي ReopenAsync (تعكس القيود أولاً). مسار
        // ReopenAsync نفسه لا يمر من هنا بل يستدعي Workflow مباشرة.
        if (string.Equals(current.Status, PayrollRunStatuses.Posted, StringComparison.OrdinalIgnoreCase)
            && string.Equals(targetStatus, PayrollRunStatuses.Calculated, StringComparison.OrdinalIgnoreCase))
            throw new ValidationAppException("validation.payroll_posted_to_calculated_forbidden");

        if (actor is not null)
        {
            await EnsureActionAsync(actor, ActionFor(targetStatus), ct);
            if (targetStatus == PayrollRunStatuses.Approved && !overrideBlockingIssues &&
                current.CreatedBy == actor.UserId && !actor.IsSuperAdmin)
                throw new ForbiddenException();
            if (overrideBlockingIssues && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                    ActionCodes.Override, ct))
                throw new ForbiddenException();
        }

        var effectiveIssues = issues is { Count: > 0 }
            ? issues
            : await _repository.ListIssuesAsync(id, ct);
        var status = _workflow.Transition(current.Status, targetStatus, effectiveIssues,
            overrideBlockingIssues, overrideReason);
        if (!await _repository.UpdateStatusAsync(id, expectedVersion, status, ct))
            throw new ConflictException("payroll.run.version_conflict");

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_runs", id.ToString(), status.ToUpperInvariant(),
                new { status = current.Status },
                new { status, reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim() }, ct);

        current.Status = status;
        current.Version++;
        return current;
    }

    public Task SaveResultAsync(PayrollResult result, CancellationToken ct = default) =>
        _repository.UpsertResultAsync(result, ct);

    public Task<Guid> RecordPaymentAsync(PayrollPayment payment, CancellationToken ct = default) =>
        _repository.AddPaymentAsync(payment, ct);

    /// <summary>
    /// طرق الدفع الحقيقية لصرف الدورة: اتحاد طرق خزائن فروع موظفي الدورة
    /// (نفس مصدر أزرار نقطة البيع — خزينة + طريقة). الدورة ذات فرع (البند 7)
    /// تُصرف من طرق فرعها وحده؛ والدورة القديمة بلا فرع تُستنتج فروعها من
    /// موظفيها كما قبل؛ والتحقق الخدمي يتم لكل موظف على فرعه عند الصرف.
    /// </summary>
    public async Task<IReadOnlyList<TreasuryMethod>> ListRunPaymentMethodsAsync(Guid runId,
        CancellationToken ct = default)
    {
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.BranchId is { } runBranch)
            return await _treasuries.ListBranchMethodsAsync(runBranch, ct);
        var branchIds = (await _repository.ListRunEmployeesAsync(runId, ct))
            .Select(x => x.BranchId)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Distinct()
            .ToList();
        if (branchIds.Count == 0)
        {
            foreach (var result in await _repository.ListResultsAsync(runId, ct))
            {
                var branchId = (await _employees.GetAsync(result.EmployeeId, ct))?.BranchId;
                if (branchId is { } branch && !branchIds.Contains(branch))
                    branchIds.Add(branch);
            }
        }

        var methods = new List<TreasuryMethod>();
        foreach (var branchId in branchIds)
            methods.AddRange(await _treasuries.ListBranchMethodsAsync(branchId, ct));
        return methods;
    }

    /// <summary>صرف الدورة بعد الترحيل، بصلاحية صرف مستقلة وIdempotency لكل موظف (لا تكرار للصرف الجزئي).
    /// المشكلة 3: هدف الإتمام = مجموع الصوافي الموجبة فقط (max(net,0)) — الصافي
    /// السالب مستثنًى من هدف الدفع (لا يُدفع ولا يُحسب مدفوعاً) ويُسجَّل بملاحظة
    /// ظاهرة على الدورة؛ وبدونه كان دفع موظف واحد يقلب الدورة Paid قبل دفع الباقين.
    /// المشكلة 12: تحديث الحالة إلى Paid/PartiallyPaid داخل معاملة الدفعات نفسها
    /// (ذري)، وإصلاح idempotent عند الاستدعاء: دورة مدفوعة بالكامل عالقة في Posted
    /// تُصلَّح حالتها أولاً بدل إرجاع 0 بصمت.</summary>
    public async Task<int> PayRunAsync(Guid runId, string paymentMethodCode, ActorContext? actor = null,
        DateTime? payDate = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodCode))
            throw new ValidationAppException("validation.payment_method_required");
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (actor is not null)
            await EnsureActionAsync(actor, ActionCodes.Pay, ct);
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid))
            throw new ValidationAppException("validation.payroll_run_not_posted");

        var results = await _repository.ListResultsAsync(runId, ct);
        var existing = await _repository.ListPaymentsAsync(runId, ct);
        var paidByEmployee = existing
            .GroupBy(x => x.EmployeeId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        // هدف الدفع: الصوافي الموجبة فقط (المشكلة 3).
        var positiveTarget = results.Where(x => x.NetAmount > 0).Sum(x => x.NetAmount);
        var paidTotal = existing.Sum(x => x.Amount);
        var toPay = results
            .Where(x => x.NetAmount > 0)
            .Select(x => (EmployeeId: x.EmployeeId, Amount: x.NetAmount - paidByEmployee.GetValueOrDefault(x.EmployeeId),
                CurrencyCode: x.CurrencyCode,
                IdempotencyKey: $"payroll:{runId:N}:{x.EmployeeId:N}"))
            .Where(x => x.Amount > 0)
            .ToList();
        if (toPay.Count == 0)
        {
            // إصلاح idempotent (المشكلة 12): دورة مدفوعة بالكامل عالقة في Posted/
            // PartiallyPaid (فشل تحديث حالة سابق) تُصلَّح حالتها هنا بدل إرجاع 0.
            if (results.Count > 0 && paidTotal + 0.005m >= positiveTarget
                && run.Status != PayrollRunStatuses.Paid)
            {
                var current = await _repository.GetAsync(runId, ct) ?? run;
                if (!await _repository.UpdateStatusAsync(runId, current.Version,
                        PayrollRunStatuses.Paid, ct))
                    throw new ConflictException("payroll.run.version_conflict");
                if (actor is not null)
                    await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "PAY",
                        new { status = run.Status },
                        new { status = PayrollRunStatuses.Paid, amount = paidTotal, count = 0,
                            repair = "stuck-posted-to-paid" }, ct);
            }
            return 0;
        }

        await EnsureNegativeNetIssueAsync(runId, results, ct);

        var userId = actor?.UserId ?? run.CreatedBy
            ?? throw new InvalidOperationException("Payroll payment requires a user (actor or run creator).");
        var entryDate = (payDate ?? DateTime.Today).Date;
        var (count, paidNow) = await PostPaymentsAsync(run, toPay, paymentMethodCode.Trim(),
            entryDate, userId, run.Version,
            now => paidTotal + now + 0.005m >= positiveTarget
                ? PayrollRunStatuses.Paid
                : PayrollRunStatuses.PartiallyPaid, ct);

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "PAY",
                new { status = run.Status },
                new { status = paidTotal + paidNow + 0.005m >= positiveTarget
                        ? PayrollRunStatuses.Paid : PayrollRunStatuses.PartiallyPaid,
                    amount = paidTotal + paidNow, count }, ct);
        return count;
    }

    /// <summary>ملاحظة ظاهرة (المشكلة 3): موظفون بصافٍ سالب/صفر مستثنون من هدف
    /// الدفع — ملاحظة تحذير واحدة على الدورة (بلا تكرار) بعدد المشمولين ومجموع صوافيهم.</summary>
    private async Task EnsureNegativeNetIssueAsync(Guid runId, IReadOnlyList<PayrollResult> results,
        CancellationToken ct)
    {
        var excluded = results.Where(x => x.NetAmount <= 0).ToList();
        if (excluded.Count == 0) return;
        var issues = await _repository.ListIssuesAsync(runId, ct);
        if (issues.Any(x => x.Code == "PAYROLL_NEGATIVE_NET_EXCLUDED")) return;
        await _repository.AddIssueAsync(new PayrollRunIssue
        {
            PayrollRunId = runId,
            Severity = PayrollIssueSeverities.Warning,
            Code = "PAYROLL_NEGATIVE_NET_EXCLUDED",
            Message = $"Excluded from payment target: {excluded.Count} employee(s) with " +
                $"non-positive net (total {excluded.Sum(x => x.NetAmount):0.00}); " +
                "they are not paid and do not count as paid."
        }, ct);
    }

    /// <summary>تجاوز ملاحظة مانعة بصلاحية مستقلة وسبب إلزامي (PAY-018) مع تسجيل تدقيق.</summary>
    public async Task<PayrollRun> OverrideIssueAsync(Guid runId, Guid issueId, string reason,
        ActorContext actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.override_reason_required");
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Override, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval, ActionCodes.Override, ct))
            throw new ForbiddenException();
        if (!await _repository.OverrideIssueAsync(issueId, reason.Trim(), actor.UserId, ct))
            throw new ValidationAppException("validation.issue_not_overrideable");
        await _audit.WriteAsync(actor, "payroll_run_issues", issueId.ToString(), "OVERRIDE",
            null, new { run_id = runId, reason }, ct);
        return await _repository.GetAsync(runId, ct)
               ?? throw new KeyNotFoundException("Payroll run was not found.");
    }

    /// <summary>إعادة فتح دورة مرحلة/مصروفة بصلاحية وسبب (PAY-042) — تعود للحساب لإنشاء تسوية موثقة.
    /// البند 2: تُمنع إعادة الفتح ما دامت توجد دفعات مسجلة للدورة (النقد خرج فعلاً)؛
    /// وإلا تُعكس قيود الاستحقاق والتسويات أولاً (ReopenPostingAsync — بتاريخ اليوم)
    /// مع تغيير الحالة إلى Calculated في نفس المعاملة، ثم تدقيق REOPEN بعدد المعكوس.</summary>
    public async Task<PayrollRun> ReopenAsync(Guid runId, int expectedVersion, string reason,
        ActorContext actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.reopen_reason_required");
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Reopen, ct))
            throw new ForbiddenException();
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Version != expectedVersion)
            throw new ConflictException("payroll.run.version_conflict");
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.Paid
            or PayrollRunStatuses.Approved))
            throw new ValidationAppException("validation.run_not_reopenable");
        // دفعات مسجلة تعني خروج نقد فعلي — عكس قيد الصرف وحده يعيد رصيد الخزينة
        // دون حركة نقدية مقابلة، فتُمنع إعادة الفتح (القرار 1).
        if ((await _repository.ListPaymentsAsync(runId, ct)).Count > 0)
            throw new ValidationAppException("validation.payroll_run_has_payments");
        // المشكلة 2: تسوية نهائية معتمدة لأي موظف من موظفي الدورة تمنع إعادة
        // الفتح — مدفوعاتها بلا دورة (payroll_run_id = NULL) فلا يكشفها فحص
        // مدفوعات الدورة؛ الحل إلغاء التسوية أولاً (CancelSettlementAsync) ثم
        // إعادة الفتح، لا عكس قيد دورة تحت قيدي تسوية قائمين.
        if (await _repository.HasApprovedSettlementForRunAsync(runId, ct))
            throw new ValidationAppException("validation.payroll_run_has_approved_settlement");
        // توحيد آلة الحالات: الانتقال عبر Workflow.Transition بدل التحديث المباشر
        // (Approved/Posted → Calculated أُضيفا إلى Allowed في البند 2).
        _workflow.Transition(run.Status, PayrollRunStatuses.Calculated,
            await _repository.ListIssuesAsync(runId, ct));
        var reversed = await _posting.ReopenPostingAsync(runId, expectedVersion, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "REOPEN",
            new { status = run.Status },
            new { status = PayrollRunStatuses.Calculated, reason = reason.Trim(), reversed }, ct);
        run.Status = PayrollRunStatuses.Calculated;
        run.Version++;
        return run;
    }

    /// <summary>صرف جزئي لموظف واحد مع Idempotency (PAY-039): لا يتكرر الطلب نفسه ولا يتجاوز المتبقي.
    /// المشكلة 3: هدف الإتمام = مجموع الصوافي الموجبة فقط؛ والصافي غير الموجب لا
    /// يُدفع أصلاً (رسالة صريحة) ولا يُحسب مدفوعاً. طفيفة 11: تُعاد القيمة
    /// المدفوعة فعلاً (paidNow) لا المطلوبة — دفعة مكررة متخطاة تعيد 0 وتُسجَّل 0.
    /// المشكلة 12: تحديث الحالة داخل معاملة الدفعات نفسها، ونتيجته لا تُتجاهل أبداً
    /// (تعارض النسخة يتراجع بالمعاملة كاملة بدل ترك حالة قديمة بصمت).</summary>
    public async Task<decimal> PayEmployeeAsync(Guid runId, Guid employeeId, string paymentMethodCode,
        decimal amount, ActorContext? actor = null, DateTime? payDate = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodCode))
            throw new ValidationAppException("validation.payment_method_required");
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (actor is not null) await EnsureActionAsync(actor, ActionCodes.Pay, ct);
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid))
            throw new ValidationAppException("validation.payroll_run_not_posted");

        var result = await _repository.GetResultAsync(runId, employeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        // الصافي غير الموجب لا يُدفع ولا يُحسب مدفوعاً (المشكلة 3).
        if (result.NetAmount <= 0)
            throw new ValidationAppException("validation.payroll_net_not_payable");
        var payments = await _repository.ListPaymentsAsync(runId, ct);
        var alreadyPaid = payments.Where(x => x.EmployeeId == employeeId).Sum(x => x.Amount);
        var remaining = result.NetAmount - alreadyPaid;
        if (remaining <= 0) throw new ValidationAppException("validation.payroll_already_paid");

        var toPay = amount <= 0 ? remaining : Math.Min(amount, remaining);
        if (toPay <= 0) throw new ValidationAppException("validation.payment_amount_invalid");

        var userId = actor?.UserId ?? run.CreatedBy
            ?? throw new InvalidOperationException("Payroll payment requires a user (actor or run creator).");
        var entryDate = (payDate ?? DateTime.Today).Date;
        var methodCode = paymentMethodCode.Trim();
        var positiveTarget = (await _repository.ListResultsAsync(runId, ct))
            .Where(x => x.NetAmount > 0).Sum(x => x.NetAmount);
        var priorPaid = payments.Sum(x => x.Amount);
        var (_, paidNow) = await PostPaymentsAsync(run,
            new[] { (EmployeeId: employeeId, Amount: toPay, CurrencyCode: result.CurrencyCode,
                IdempotencyKey: $"payroll:{runId:N}:{employeeId:N}:{methodCode}:{toPay:0.##}") },
            methodCode, entryDate, userId, run.Version,
            now => priorPaid + now + 0.005m >= positiveTarget
                ? PayrollRunStatuses.Paid
                : PayrollRunStatuses.PartiallyPaid, ct);

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_payments", employeeId.ToString(), "PAY",
                null, new { run_id = runId, employee_id = employeeId, amount = paidNow,
                    requested = toPay, method = paymentMethodCode,
                    status = priorPaid + paidNow + 0.005m >= positiveTarget
                        ? PayrollRunStatuses.Paid : PayrollRunStatuses.PartiallyPaid }, ct);
        return paidNow;
    }

    /// <summary>
    /// نواة الصرف المشتركة (جماعي/فردي) — البند 1:
    /// (أ) التحقق من الطريقة لكل موظف على فرعه؛ (ب) فحص رصيد الخزينة النقدية
    /// مانعاً على إجمالي كل خزينة قبل أي كتابة؛ (ج) ثم في معاملة واحدة:
    /// صف الدفعة + قيد الصرف + تثبيت القيد على الدفعة + رابط <c>payment:{employeeId}</c>.
    /// قيد الصرف مدين <c>payroll_payable</c> فقط — حصة صاحب العمل
    /// (<c>payroll_employer_payable</c>) لا تدخل قيد الصرف إطلاقاً.
    /// المشكلة 12: عند تمرير <c>targetFor</c> يُحدَّث status الدورة داخل المعاملة
    /// نفسها (ذري مع الدفعات) — تعارض النسخة يتراجع بالمعاملة كاملة، فلا دورة
    /// مدفوعة عالقة في Posted أبداً.
    /// </summary>
    private async Task<(int Count, decimal Total)> PostPaymentsAsync(PayrollRun run,
        IReadOnlyList<(Guid EmployeeId, decimal Amount, string CurrencyCode, string IdempotencyKey)> toPay,
        string paymentMethodCode, DateTime entryDate, Guid userId, int expectedVersion,
        Func<decimal, string>? targetFor, CancellationToken ct)
    {
        var payableAccount = await GetPayrollPayableAccountAsync(ct);
        var plans = new List<PaymentPlan>();
        foreach (var (employeeId, amount, currencyCode, idempotencyKey) in toPay)
        {
            var employee = await _employees.GetAsync(employeeId, ct)
                ?? throw new ValidationAppException("validation.payroll_result_not_found");
            if (employee.BranchId is not { } branchId)
                throw new ValidationAppException("validation.payroll_employee_no_branch",
                    new Dictionary<string, string> { ["employee"] = employee.NameAr });
            var method = await _paymentPosting.GetBranchMethodAsync(branchId, paymentMethodCode, ct)
                ?? throw new ValidationAppException("validation.payroll_payment_method_invalid",
                    new Dictionary<string, string> { ["method"] = paymentMethodCode });
            // نقدي: حساب الخزينة نفسها؛ غير نقدي: حساب المقاصة الخاص بالطريقة،
            // وإن لم يُربط حساب مقاصة فحساب الخزينة (نفس قاعدة سطور السندات).
            var creditAccount = method.IsCashTreasury
                ? method.TreasuryAccountId
                : method.ClearingAccountId ?? method.TreasuryAccountId;
            plans.Add(new PaymentPlan(employeeId, amount, currencyCode, idempotencyKey,
                branchId, method, creditAccount));
        }

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // فحص الفترة المسبق في مسار الصرف (فجوة البند 1 — الخطة البند 3): لكل فرع
            // مميز، فحص أن تاريخ الصرف داخل فترة مفتوحة قبل أي كتابة — فشل الفحص
            // يرفض الصرف كاملاً برسالة التحقق المسماة.
            foreach (var branchId in plans.Select(p => p.BranchId).Distinct())
                await _repository.AssertPeriodOpenAsync(DateOnly.FromDateTime(entryDate), branchId, ct);

            // فحص الرصيد مانعاً قبل تسجيل أي دفعة: إجمالي كل خزينة نقدية على حدة.
            foreach (var group in plans
                         .Where(p => p.Method.IsCashTreasury)
                         .GroupBy(p => p.Method.TreasuryId))
                await _paymentPosting.EnsureTreasuryCoversAsync(connection, tx,
                    group.Key, group.Sum(p => p.Amount), ct);

            var count = 0;
            var total = 0m;
            foreach (var plan in plans)
            {
                var paymentId = Guid.CreateVersion7();
                var storedId = await _repository.AddPaymentAsync(connection, tx, new PayrollPayment
                {
                    Id = paymentId, PayrollRunId = run.Id, EmployeeId = plan.EmployeeId,
                    PaymentMethodCode = paymentMethodCode, Amount = plan.Amount,
                    CurrencyCode = plan.CurrencyCode, Status = "paid",
                    TreasuryId = plan.Method.TreasuryId, PaidAt = entryDate,
                    IdempotencyKey = plan.IdempotencyKey
                }, ct);
                if (storedId != paymentId)
                    continue; // دفعة مسجلة من قبل بنفس مفتاح عدم التكرار — لا قيد ثانٍ.
                var entryId = await _paymentPosting.CreatePaymentEntryAsync(connection, tx,
                    new PayrollPaymentEntryInput(paymentId, plan.BranchId, entryDate,
                        $"PAYROLL-PAY-{run.Id:N}",
                        $"Payroll payment {run.SalaryFrom:yyyy-MM-dd} - {run.SalaryTo:yyyy-MM-dd} / {plan.EmployeeId}",
                        payableAccount, plan.CreditAccountId, plan.Amount,
                        plan.Method.TreasuryType),
                    userId, ct);
                await _repository.SetPaymentJournalAsync(connection, tx, paymentId, entryId, ct);
                await _repository.SaveJournalLinkAsync(connection, tx, run.Id, plan.EmployeeId,
                    entryId, "payment", ct);
                count++;
                total += plan.Amount;
            }

            // المشكلة 12: تحديث الحالة ذرياً مع الدفعات في نفس المعاملة.
            if (targetFor is not null)
            {
                var target = targetFor(total);
                if (!await _repository.UpdateStatusAsync(connection, tx, run.Id,
                        expectedVersion, target, ct))
                    throw new ConflictException("payroll.run.version_conflict");
            }

            await tx.CommitAsync(ct);
            return (count, total);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private sealed record PaymentPlan(Guid EmployeeId, decimal Amount, string CurrencyCode,
        string IdempotencyKey, Guid BranchId, PayrollPaymentMethod Method, Guid CreditAccountId);

    private async Task<Guid> GetPayrollPayableAccountAsync(CancellationToken ct)
    {
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        if (!defaults.TryGetValue(PostingKeys.PayrollPayable, out var account))
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.PayrollPayable, ["module"] = "payroll"
                });
        return account;
    }

    /// <summary>إغلاق الفترة بعد الصرف: يمنع التعديل المباشر ويحوّل أي تغيير لاحق إلى تسوية (بند 15.5).</summary>
    public async Task<PayrollRun> CloseAsync(Guid runId, int expectedVersion, ActorContext actor,
        CancellationToken ct = default)
    {
        await EnsureActionAsync(actor, ActionCodes.Close, ct);
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Version != expectedVersion)
            throw new ConflictException("payroll.run.version_conflict");
        if (run.Status is not (PayrollRunStatuses.Paid or PayrollRunStatuses.PartiallyPaid))
            throw new ValidationAppException("validation.run_not_closable");
        // توحيد آلة الحالات: الانتقال عبر Workflow.Transition (PartiallyPaid → Closed
        // أُضيف إلى Allowed في البند 2؛ وPaid → Closed كان موجوداً).
        _workflow.Transition(run.Status, PayrollRunStatuses.Closed,
            await _repository.ListIssuesAsync(runId, ct));
        if (!await _repository.UpdateStatusAsync(runId, expectedVersion, PayrollRunStatuses.Closed, ct))
            throw new ConflictException("payroll.run.version_conflict");
        await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "CLOSE",
            new { status = run.Status }, new { status = PayrollRunStatuses.Closed }, ct);
        run.Status = PayrollRunStatuses.Closed;
        run.Version++;
        return run;
    }

    private async Task EnsureActionAsync(ActorContext actor, string action, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, action, ct)) return;
        if (action == ActionCodes.Approve &&
            await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval, ActionCodes.Approve, ct))
            return;
        throw new ForbiddenException();
    }

    private static string ActionFor(string targetStatus) => targetStatus switch
    {
        PayrollRunStatuses.Calculating => ActionCodes.Calculate,
        PayrollRunStatuses.UnderReview => ActionCodes.Edit,
        PayrollRunStatuses.Approved => ActionCodes.Approve,
        PayrollRunStatuses.Posted => ActionCodes.Post,
        PayrollRunStatuses.Paid or PayrollRunStatuses.PartiallyPaid => ActionCodes.Pay,
        PayrollRunStatuses.Cancelled or PayrollRunStatuses.Closed => ActionCodes.Close,
        _ => ActionCodes.Edit
    };
}
