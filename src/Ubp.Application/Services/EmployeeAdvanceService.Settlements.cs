using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// شاشة سلف وقروض الموظفين: فلترة السلف والعرض بالمتبقي، التسويات (نقدًا/حساب/مرتب)،
/// خطة التقسيط، والتسجيلات الجديدة على الحسابات المربوطة بالموظفين — 0226.
/// </summary>
public sealed partial class EmployeeAdvanceService
{
    /// <summary>قائمة السلف مع المسدد والمتبقي والأقساط وحالة التسوية.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceRow>> ListDetailedAsync(ActorContext actor,
        EmployeeAdvanceFilter filter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        EnsureScope(actor, filter.BranchId);
        return await _repo.ListDetailedAsync(filter, ct);
    }

    /// <summary>التسجيلات الجديدة على الحسابات المربوطة بالموظفين (علاجية/سلف) غير المسوّاة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvancePosting>> ListLinkedPostingsAsync(
        ActorContext actor, EmployeeAdvanceFilter filter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        EnsureScope(actor, filter.BranchId);
        return await _repo.ListLinkedPostingsAsync(filter, ct);
    }

    /// <summary>حركات تسوية سلفة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceMovement>> MovementsAsync(ActorContext actor,
        Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.ListMovementsAsync(advanceId, ct);
    }

    /// <summary>خطة أقساط السلفة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> InstallmentsAsync(
        ActorContext actor, Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.ListInstallmentsAsync(advanceId, ct);
    }

    /// <summary>
    /// طلب سلفة جديد من شاشة السلف (مسودة — البند 8، بدون اشتراط صلاحية شاشة
    /// المصروفات): يُنشأ الطلب بلا قيد، ويُعتمد ويُصرف لاحقاً عبر
    /// <c>ApproveAndDisburseAsync</c> — إلا إن كان وضع الاعتماد في السياسة
    /// 'immediate' (البند (أ)) فيُعتمد ويُصرف فوراً في نفس الخطوة.
    /// </summary>
    public async Task<EmployeeAdvance> CreateFromLoansAsync(ActorContext actor,
        EmployeeAdvanceInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        return await CreateDraftAndMaybeDisburseAsync(actor, input, ct);
    }

    /// <summary>
    /// إنشاء مسودة سلفة، ثم صرفها فوراً إن كان وضع الاعتماد في سياسة السلف
    /// 'immediate' (البند (أ)) — من شاشتي السلف والمصروفات معاً.
    /// الصرف الفوري يعيد استخدام <c>ApproveAndDisburseAsync</c> في المستودع
    /// (نفس فحوصات لحظة الصرف — الحد والأهلية ورصيد الخزينة — ونفس القيد
    /// والخطة التلقائية) بدل مسار <c>CreateAndPostAsync</c> القديم الذي
    /// يفتقد تلك الفحوصات والخطة؛ والنتيجة الظاهرة مطابقة لمسار ما قبل
    /// البند 8 (سلفة 'posted' بقيدها وحركة خزينتها).
    /// فصل المهام لا ينطبق هنا عمداً: لا توجد خطوة اعتماد منفصلة — السياسة
    /// نفسها (ويضبطها من يملك صلاحية التعديل على شاشة السلف) هي الاعتماد،
    /// كما كان الإنشاء قبل البند 8 بلا اعتماد أصلاً؛ لذا يُستدعى المستودع
    /// مباشرة متجاوزاً فحص «المعتمِد ≠ المنشئ» الخاص بخطوة الاعتماد المنفصلة.
    /// وإن فشل الصرف (رصيد خزينة مثلاً) تبقى المسودة قائمة بلا قيد ليعتمدها
    /// مستخدم آخر لاحقاً — لا يُحذف شيء.
    /// </summary>
    private async Task<EmployeeAdvance> CreateDraftAndMaybeDisburseAsync(ActorContext actor,
        EmployeeAdvanceInput input, CancellationToken ct)
    {
        var settings = await _repo.GetLoanSettingsAsync(ct);
        var advance = await _repo.CreateDraftAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", advance.Id.ToString(), "INSERT", null,
            new { advance.DocNo, advance.EmployeeId, advance.Amount, advance.ChargeAccountId,
                advance.Status }, ct);
        if (settings.ApprovalMode != PayrollLoanApprovalModes.Immediate)
            return advance;
        var disbursed = await _repo.ApproveAndDisburseAsync(advance.Id, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", disbursed.Id.ToString(), "UPDATE", null,
            new { disbursed.DocNo, disbursed.EmployeeId, disbursed.Amount, disbursed.Status,
                disbursed.JournalEntryId }, ct);
        return disbursed;
    }

    /// <summary>
    /// اعتماد طلب سلفة وصرفه (البند 8): صلاحية PayrollLoans/Approve، وفصل
    /// مهام — المعتمِد ≠ المنشئ إلا سوبر أدمن (نفس نمط الدورات
    /// PayrollRunService.cs). فحوصات لحظة الصرف (الحد/الأهلية/الرصيد) في
    /// المستودع داخل معاملة الصرف نفسها.
    /// </summary>
    public async Task<EmployeeAdvance> ApproveAndDisburseAsync(ActorContext actor,
        Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Approve,
            ct: ct);
        var current = await _repo.GetAsync(advanceId, ct)
            ?? throw new ValidationAppException("validation.advance_not_found");
        BranchScope.Ensure(actor, current.BranchId);
        if (current.CreatedBy == actor.UserId && !actor.IsSuperAdmin)
            throw new ForbiddenException();
        var advance = await _repo.ApproveAndDisburseAsync(advanceId, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", advance.Id.ToString(), "UPDATE", null,
            new { advance.DocNo, advance.EmployeeId, advance.Amount, advance.Status,
                advance.JournalEntryId }, ct);
        return advance;
    }

    /// <summary>رفض طلب سلفة بسبب إلزامي (صلاحية Approve — البند 8).</summary>
    public async Task<EmployeeAdvance> RejectAsync(ActorContext actor, Guid advanceId,
        string reason, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Approve,
            ct: ct);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.required_fields");
        var current = await _repo.GetAsync(advanceId, ct)
            ?? throw new ValidationAppException("validation.advance_not_found");
        BranchScope.Ensure(actor, current.BranchId);
        var advance = await _repo.RejectAsync(advanceId, reason, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", advance.Id.ToString(), "UPDATE", null,
            new { advance.DocNo, advance.EmployeeId, advance.Amount, advance.Status, reason }, ct);
        return advance;
    }

    /// <summary>إلغاء مسودة من منشئها قبل الاعتماد (البند 8 — المنشئ فقط،
    /// ويُفحص في المستودع).</summary>
    public async Task<EmployeeAdvance> CancelDraftAsync(ActorContext actor, Guid advanceId,
        CancellationToken ct = default)
    {
        var current = await _repo.GetAsync(advanceId, ct)
            ?? throw new ValidationAppException("validation.advance_not_found");
        BranchScope.Ensure(actor, current.BranchId);
        var advance = await _repo.CancelDraftAsync(advanceId, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", advance.Id.ToString(), "UPDATE", null,
            new { advance.DocNo, advance.EmployeeId, advance.Amount, advance.Status }, ct);
        return advance;
    }

    /// <summary>سياسة السلف (البند 8).</summary>
    public async Task<PayrollLoanSettings> GetLoanSettingsAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.GetLoanSettingsAsync(ct);
    }

    /// <summary>حفظ سياسة السلف (صلاحية Edit على شاشة السلف — البند 8).</summary>
    public async Task<PayrollLoanSettings> SaveLoanSettingsAsync(ActorContext actor,
        PayrollLoanSettings settings, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Edit, ct: ct);
        var saved = await _repo.SaveLoanSettingsAsync(settings, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_loan_settings", "singleton", "UPDATE", null,
            new { saved.MaxMonths, saved.MaxAmount, saved.LimitBasis, saved.AllowMultipleOpen,
                saved.LimitScope, saved.DefaultInstallments, saved.DefaultEveryMonths,
                saved.FirstDueInMonths, saved.ApprovalMode }, ct);
        return saved;
    }

    /// <summary>تسوية سلفة/تسجيل موظف: نقدًا من الخزينة أو على حساب محدد أو ضمن المرتب.</summary>
    public async Task<EmployeeAdvanceSettlement> SettleAsync(ActorContext actor,
        EmployeeAdvanceSettlementInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        var settlement = await _repo.SettleAsync(input, actor.UserId, ct);
        BranchScope.Ensure(actor, settlement.BranchId);
        await _audit.WriteAsync(actor, "employee_advance_settlements", settlement.Id.ToString(),
            "INSERT", null, new
            {
                settlement.DocNo, settlement.AdvanceId, settlement.SourceLineId,
                settlement.EmployeeId, settlement.Amount, settlement.Method
            }, ct);
        return settlement;
    }

    /// <summary>إنشاء خطة تقسيط للسلفة (أقساط شهرية/دورية).</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> CreatePlanAsync(
        ActorContext actor, EmployeeAdvancePlanInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        var plan = await _repo.CreatePlanAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advance_installments", input.AdvanceId.ToString(),
            "INSERT", null, new { input.AdvanceId, input.Count, input.EveryMonths, Total = plan.Sum(p => p.Amount) }, ct);
        return plan;
    }

    /// <summary>إنشاء خطة تقسيط لجزاء (أقساط شهرية/دورية) — الإصلاح 1.</summary>
    public async Task<IReadOnlyList<EmployeePenaltyInstallment>> CreatePenaltyPlanAsync(
        ActorContext actor, PenaltyPlanInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        var plan = await _repo.CreatePenaltyPlanAsync(input, actor.UserId, ct);
        var penaltyId = plan.FirstOrDefault()?.PenaltyId ?? input.PenaltyId;
        await _audit.WriteAsync(actor, "employee_penalty_installments", penaltyId.ToString(),
            "INSERT", null, new { PenaltyId = penaltyId, input.Count, input.EveryMonths, Total = plan.Sum(p => p.Amount) }, ct);
        return plan;
    }

    /// <summary>الحسابات المربوطة بالشاشة (سلف/علاج) — 0227.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceLinkedAccount>> LinkedAccountsAsync(
        ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        return await _repo.ListLinkedAccountsAsync(ct);
    }

    /// <summary>ربط حساب سلف/علاج بالشاشة (اختياريًا لموظف محدد) — 0227.</summary>
    public async Task<EmployeeAdvanceLinkedAccount> AddLinkedAccountAsync(ActorContext actor,
        EmployeeAdvanceLinkedAccountInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Edit, ct: ct);
        var linked = await _repo.AddLinkedAccountAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advance_linked_accounts", linked.Id.ToString(),
            "INSERT", null, new { linked.AccountId, linked.EmployeeId, linked.Kind }, ct);
        return linked;
    }

    /// <summary>فك ربط حساب من الشاشة — 0227.</summary>
    public async Task RemoveLinkedAccountAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Edit, ct: ct);
        await _repo.RemoveLinkedAccountAsync(id, ct);
        await _audit.WriteAsync(actor, "employee_advance_linked_accounts", id.ToString(), "DELETE",
            new { Id = id }, null, ct);
    }

    private static void EnsureScope(ActorContext actor, Guid? branchId)
    {
        if (branchId is { } selected && selected != Guid.Empty)
            BranchScope.Ensure(actor, selected);
    }
}
