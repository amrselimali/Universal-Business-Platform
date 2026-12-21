using Dapper;
using Npgsql;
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
public sealed partial class PayrollRunService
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
    // فحوصات المرحلة 3 قبل الاعتماد وخطة السداد (0288) — اختيارية حتى
    // لا تنكسر منشئات الاختبارات؛ بلا تفعيل من الشاشة لا أثر لها.
    private readonly PayrollValidationService? _validation;
    private readonly IPayrollValidationRepository? _validationRepo;
    // رؤية الإدارة العليا لقراءات العرض (0326) — الافتراضي الإخفاء.
    private readonly SeniorVisibilityContext _seniorContext;

    public PayrollRunService(IPayrollRunRepository repository, PayrollRunWorkflow workflow,
        PermissionService permissions, PayrollAuditWriter audit,
        IEmployeeRepository employees, IAccountingSettingsRepository settings,
        ITreasuryRepository treasuries, IPayrollPaymentPostingRepository paymentPosting,
        PayrollPostingService posting, IDbConnectionFactory factory,
        IPayrollConfigurationRepository configuration, IBranchRepository branches,
        PayrollValidationService? validation = null,
        IPayrollValidationRepository? validationRepo = null,
        SeniorVisibilityContext? seniorContext = null)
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
        _validation = validation;
        _validationRepo = validationRepo;
        _seniorContext = seniorContext ?? new SeniorVisibilityContext();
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
        {
            await _permissions.RequireAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Create, ct: ct);
            BranchScope.Ensure(actor, run.BranchId.Value);
        }
        if (run.GroupId is { } groupId &&
            (await _configuration.ListGroupsAsync(ct)).All(g => g.Id != groupId))
            throw new ValidationAppException("validation.payroll_run_group_invalid");
        if (run.ExpectedPaymentDate is { } expected && expected < run.SalaryTo)
            throw new ValidationAppException("validation.payroll_expected_payment_before_salary_to");
        // حارس تكرار الفترة (0260 — الحرجة 2): دورة عادية واحدة لكل (فرع، مجموعة،
        // فترة مرتب متداخلة). بدونه كان يمكن إنشاء دورتين لنفس الشهر وحسابهما
        // واعتمادهما وترحيلهما وصرفهما، فيُدفع المرتب مرتين ويُضاعف المصروف.
        // الملغاة لا تُحسب (إعادة المحاولة بعد الإلغاء مشروعة)، ودورات التسوية
        // (ADJUSTMENT) مستثناة لأنها تغطي نفس الفترة عمداً.
        // الفحص+الإدراج في معاملة واحدة بقفل استشاري على الفرع — الفحص السابق
        // خارج المعاملة كان سباقاً (إنشاءان متزامنان يجتازان الفحص معاً).
        if (!PayrollRunTypes.IsAdjustment(run.RunType))
        {
            await using var connection = await _factory.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_xact_lock(hashtext('ubp_payroll_overlap:' || @branchId::text))",
                new { branchId = run.BranchId.Value }, tx, cancellationToken: ct));
            var overlap = await _repository.FindOverlappingRunIdAsync(connection, tx,
                run.BranchId.Value, run.GroupId, run.SalaryFrom, run.SalaryTo, run.Id, ct);
            if (overlap is { } existingRunId)
                throw new ValidationAppException("validation.payroll_period_overlap",
                    new Dictionary<string, string>
                    {
                        ["run"] = existingRunId.ToString(),
                        ["from"] = run.SalaryFrom.ToString("yyyy-MM-dd"),
                        ["to"] = run.SalaryTo.ToString("yyyy-MM-dd")
                    });
            run.CreatedBy ??= actor?.UserId;
            var id = await _repository.CreateAsync(connection, tx, run, run.CreatedBy, ct);
            await tx.CommitAsync(ct);
            return id;
        }
        run.CreatedBy ??= actor?.UserId;
        return await _repository.CreateAsync(run, run.CreatedBy, ct);
    }

    public Task<IReadOnlyList<PayrollRun>> ListAsync(CancellationToken ct = default) =>
        _repository.ListAsync(ct);

    /// <summary>دورات ضمن نطاق فروع المستخدم فقط (التقارير) — المشرف العام يرى الكل.</summary>
    public async Task<IReadOnlyList<PayrollRun>> ListAsync(ActorContext actor, CancellationToken ct = default)
    {
        var runs = await _repository.ListAsync(ct);
        if (actor.IsSuperAdmin) return runs;
        return runs.Where(r => r.BranchId is { } b && actor.CanAccessBranch(b)).ToList();
    }

    public Task<PayrollRun?> GetAsync(Guid id, CancellationToken ct = default) =>
        _repository.GetAsync(id, ct);

    /// <summary>نتائج للعرض: صفوف المحجوبين غائبة بلا صلاحية (0326).</summary>
    public async Task<IReadOnlyList<PayrollResult>> ListResultsAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = await _repository.ListResultsAsync(payrollRunId, ct);
        var hidden = await HiddenEmployeeIdsAsync(ct);
        return hidden.Count == 0 ? rows
            : rows.Where(r => !hidden.Contains(r.EmployeeId)).ToList();
    }

    /// <summary>دفعات للعرض: دفعات المحجوبين غائبة بلا صلاحية (0326).</summary>
    public async Task<IReadOnlyList<PayrollPayment>> ListPaymentsAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = await _repository.ListPaymentsAsync(payrollRunId, ct);
        var hidden = await HiddenEmployeeIdsAsync(ct);
        return hidden.Count == 0 ? rows
            : rows.Where(p => !hidden.Contains(p.EmployeeId)).ToList();
    }

    public Task<IReadOnlyList<PayrollResultDetail>> ListResultDetailsAsync(Guid payrollResultId,
        CancellationToken ct = default) => _repository.ListResultDetailsAsync(payrollResultId, ct);

    /// <summary>تفاصيل بنود الدورة للعرض — بلا بنود المحجوبين (0326).</summary>
    public async Task<IReadOnlyList<PayrollResultDetail>> ListRunResultDetailsAsync(
        Guid payrollRunId, CancellationToken ct = default)
    {
        var details = await _repository.ListRunResultDetailsAsync(payrollRunId, ct);
        var hidden = await HiddenEmployeeIdsAsync(ct);
        if (hidden.Count == 0) return details;
        var hiddenResultIds = (await _repository.ListResultsAsync(payrollRunId, ct))
            .Where(r => hidden.Contains(r.EmployeeId)).Select(r => r.Id).ToHashSet();
        return details.Where(d => !hiddenResultIds.Contains(d.PayrollResultId)).ToList();
    }

    /// <summary>ملاحظات الدورة للعرض: أسماء المحجوبين مقنّعة (0326).</summary>
    public async Task<IReadOnlyList<PayrollRunIssue>> ListIssuesAsync(Guid payrollRunId,
        CancellationToken ct = default) =>
        await MaskIssuesAsync(await _repository.ListIssuesAsync(payrollRunId, ct), ct);

    /// <summary>
    /// إجماليات الدورة تشمل المحجوبين (مطابقة للصرف) مع علم تنبيه —
    /// 0326. قراءات الحساب الداخلية تقرأ المستودع مباشرة.
    /// </summary>
    public async Task<PayrollRunTotals> GetTotalsAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        var totals = await _repository.GetTotalsAsync(payrollRunId, ct);
        var hidden = await HiddenEmployeeIdsAsync(ct);
        totals.IncludesHiddenEmployees = hidden.Count > 0
            && (await _repository.ListResultsAsync(payrollRunId, ct))
                .Any(r => hidden.Contains(r.EmployeeId));
        return totals;
    }

    /// <summary>سجل تنفيذ الموظفين للعرض — بلا المحجوبين بلا صلاحية (0326).</summary>
    public async Task<IReadOnlyList<PayrollRunEmployeeState>> ListRunEmployeesAsync(
        Guid payrollRunId, CancellationToken ct = default)
    {
        var rows = await _repository.ListRunEmployeesAsync(payrollRunId, ct);
        var hidden = await HiddenEmployeeIdsAsync(ct);
        return hidden.Count == 0 ? rows
            : rows.Where(r => !hidden.Contains(r.EmployeeId)).ToList();
    }

    /// <summary>إحصاء حالة موظفي الدورة من الصفوف المعروضة نفسها (0326).</summary>
    public async Task<PayrollRunEmployeeStats> GetRunEmployeeStatsAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        if (_seniorContext.CanViewSeniorManagement)
            return await _repository.GetRunEmployeeStatsAsync(payrollRunId, ct);
        var rows = await ListRunEmployeesAsync(payrollRunId, ct);
        return new PayrollRunEmployeeStats
        {
            Total = rows.Count,
            Pending = rows.Count(r => r.CalculationStatus == PayrollRunEmployeeStatuses.Pending),
            Calculating = rows.Count(r =>
                r.CalculationStatus == PayrollRunEmployeeStatuses.Calculating),
            Calculated = rows.Count(r =>
                r.CalculationStatus == PayrollRunEmployeeStatuses.Calculated),
            Failed = rows.Count(r => r.CalculationStatus == PayrollRunEmployeeStatuses.Failed),
            Skipped = rows.Count(r => r.CalculationStatus == PayrollRunEmployeeStatuses.Skipped)
        };
    }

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
            // فصل المهام: منشئ الدورة لا يعتمدها أبداً — حتى مع تجاوز الملاحظات المانعة.
            if (targetStatus == PayrollRunStatuses.Approved &&
                current.CreatedBy == actor.UserId && !actor.IsSuperAdmin)
                throw new ForbiddenException();
            if (overrideBlockingIssues && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                    ActionCodes.Override, ct))
                throw new ForbiddenException();
        }

        // فحوصات قبل الاعتماد (0288): عند الإرسال للمراجعة أو الاعتماد
        // تُعاد الفحوصات المفعّلة على البيانات الحالية وتُسجَّل ملاحظاتها
        // بالدليل (مع حفظ التجاوزات الموثقة)؛ المانعة تمنع الاعتماد
        // بآلية التجاوز القائمة، وبلا تفعيل لا يتغير شيء.
        if (_validation is not null && issues is not { Count: > 0 }
            && targetStatus is PayrollRunStatuses.UnderReview
                or PayrollRunStatuses.Approved)
        {
            var findings = await _validation.RunPreApprovalChecksAsync(current, ct);
            await _validation.RecordFindingsAsync(id, findings, ct);
        }

        var effectiveIssues = issues is { Count: > 0 }
            ? issues
            : await _repository.ListIssuesAsync(id, ct);
        var status = _workflow.Transition(current.Status, targetStatus, effectiveIssues,
            overrideBlockingIssues, overrideReason);
        if (!await _repository.UpdateStatusAsync(id, expectedVersion, status, ct))
            throw new ConflictException("payroll.run.version_conflict");
        await ReleaseRunAdjustmentsAsync(status, id, actor, ct);

        // سلف الصافي السالب (0313): تُلغى مسوداتها مع إلغاء الدورة (لا شيء رُحّل
        // بعد)؛ والمرحّلة تُعكس قيودها في مسار إعادة الفتح.
        if (string.Equals(status, PayrollRunStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            await _repository.CancelDraftNegativeNetAdvancesAsync(id, ct);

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

    /// <summary>حفظ تعليق حر على ملاحظة الدورة (0311) بصلاحية التجاوز — بلا تغيير للحساب.</summary>
    public async Task<PayrollRun> CommentIssueAsync(Guid runId, Guid issueId, string? comment,
        ActorContext actor, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Override, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval, ActionCodes.Override, ct))
            throw new ForbiddenException();
        if (!await _repository.SetIssueCommentAsync(issueId, comment, ct))
            throw new ValidationAppException("validation.issue_not_found");
        await _audit.WriteAsync(actor, "payroll_run_issues", issueId.ToString(), "COMMENT",
            null, new { run_id = runId, comment }, ct);
        return await _repository.GetAsync(runId, ct)
               ?? throw new KeyNotFoundException("Payroll run was not found.");
    }

    /// <summary>موافقة على ملاحظة أو إلغاؤها (0311): الموافقة تُغلقها مثل التجاوز.</summary>
    public async Task<PayrollRun> ApproveIssueAsync(Guid runId, Guid issueId, bool approved,
        ActorContext actor, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Override, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PayrollReviewApproval, ActionCodes.Override, ct))
            throw new ForbiddenException();
        if (!await _repository.SetIssueApprovedAsync(issueId, approved, actor.UserId, ct))
            throw new ValidationAppException("validation.issue_not_found");
        await _audit.WriteAsync(actor, "payroll_run_issues", issueId.ToString(),
            approved ? "APPROVE" : "UNAPPROVE", null, new { run_id = runId }, ct);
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

}
