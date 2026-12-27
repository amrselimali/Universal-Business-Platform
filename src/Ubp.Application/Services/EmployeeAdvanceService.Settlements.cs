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
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
        EnsureScope(actor, filter.BranchId);
        return await _repo.ListDetailedAsync(filter, ct);
    }

    /// <summary>التسجيلات الجديدة على الحسابات المربوطة بالموظفين (علاجية/سلف) غير المسوّاة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvancePosting>> ListLinkedPostingsAsync(
        ActorContext actor, EmployeeAdvanceFilter filter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
        EnsureScope(actor, filter.BranchId);
        return await _repo.ListLinkedPostingsAsync(filter, ct);
    }

    /// <summary>حركات تسوية سلفة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceMovement>> MovementsAsync(ActorContext actor,
        Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
        return await _repo.ListMovementsAsync(advanceId, ct);
    }

    /// <summary>خطة أقساط السلفة.</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> InstallmentsAsync(
        ActorContext actor, Guid advanceId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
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
        await EnsureEmployeeVisibleAsync(actor, input.EmployeeId, ct);
        return await CreateDraftAndMaybeDisburseAsync(actor, input, ScreenCodes.PayrollLoans, ct);
    }

    /// <summary>
    /// إنشاء مسودة سلفة، ثم صرفها فوراً إن كان وضع الاعتماد في سياسة السلف
    /// 'immediate' (البند (أ)) — من شاشتي السلف والمصروفات معاً.
    /// الصرف الفوري ذري في <c>CreateAndDisburseAsync</c> (إنشاء وصرف في
    /// معاملة واحدة): عند فشل الصرف لأي سبب (رصيد خزينة غير كافٍ، حد،
    /// أهلية) تتراجع العملية كاملة — لا صف سلفة ولا قيد ولا خطة — ويظهر
    /// للمستخدم رسالة الخطأ فقط ليعيد المحاولة بعد إصلاح السبب. هذا تراجع
    /// معاملتي وليس حذفاً. أما وضع المسودة فتبقى المسودة قائمة كما هي.
    /// فصل المهام لا ينطبق في الوضع الفوري عمداً: لا توجد خطوة اعتماد
    /// منفصلة — السياسة نفسها (ويضبطها من يملك صلاحية التعديل على شاشة
    /// السلف) هي الاعتماد، كما كان الإنشاء قبل البند 8 بلا اعتماد أصلاً.
    /// </summary>
    private async Task<EmployeeAdvance> CreateDraftAndMaybeDisburseAsync(ActorContext actor,
        EmployeeAdvanceInput input, string screenCode, CancellationToken ct,
        bool normalizeControlled = true)
    {
        // صلاحية التحكم في المصدر/التاريخ/الأقساط: بلا الصلاحية تُثبَّت القيم الافتراضية
        // (خزينة الفرع + تاريخ يوم التسجيل + قسط واحد) قبل أي تحقق أو كتابة — 0280.
        // زر «يخصم من موظف» مصدره حساب المصروف حتماً وتاريخه اليوم وقسطه
        // واحد من الخدمة نفسها، فلا تطبيع يقلب مصدره إلى خزينة (0368).
        if (normalizeControlled)
            NormalizeControlledFields(input,
                await _permissions.HasAsync(actor, screenCode,
                    ActionCodes.AdvanceSourceControl, ct));

        // حارس دخول (مسارا المسودة والفوري معاً — كلاهما يحسم حساب الصرف عند
        // الإنشاء): بلا حساب صرف صريح في الطلب يلزم الافتراضي employee_advances
        // مربوطاً، وإلا رُفض الإنشاء قبل أي كتابة برسالة تسمّي المفتاح.
        if (input.ChargeAccountId is not { } charge || charge == Guid.Empty)
            await RequireDefaultAsync(PostingKeys.EmployeeAdvances, "expenses", ct);

        var settings = await _repo.GetLoanSettingsAsync(ct);
        if (settings.ApprovalMode != PayrollLoanApprovalModes.Immediate)
        {
            var draft = await _repo.CreateDraftAsync(input, actor.UserId, ct);
            await _audit.WriteAsync(actor, "employee_advances", draft.Id.ToString(), "INSERT", null,
                new { draft.DocNo, draft.EmployeeId, draft.Amount, draft.ChargeAccountId,
                    draft.Status }, ct);
            return draft;
        }
        var disbursed = await _repo.CreateAndDisburseAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "employee_advances", disbursed.Id.ToString(), "INSERT", null,
            new { disbursed.DocNo, disbursed.EmployeeId, disbursed.Amount, disbursed.ChargeAccountId,
                disbursed.Status, disbursed.JournalEntryId }, ct);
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
        await EnsureEmployeeVisibleAsync(actor, current.EmployeeId, ct);
        BranchScope.Ensure(actor, current.BranchId);
        if (current.CreatedBy == actor.UserId && !actor.IsSuperAdmin)
            throw new ForbiddenException();
        // حارس دخول: مسودة بلا حساب صرف مخزّن (صف قديم/بلا حلّ) يلزمها الافتراضي
        // employee_advances مربوطاً قبل الصرف، وإلا رُفض الصرف برسالة تسمّي المفتاح.
        if (current.ChargeAccountId == Guid.Empty)
            await RequireDefaultAsync(PostingKeys.EmployeeAdvances, "expenses", ct);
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
        await EnsureEmployeeVisibleAsync(actor, current.EmployeeId, ct);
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
        await EnsureEmployeeVisibleAsync(actor, current.EmployeeId, ct);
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

    /// <summary>تسوية سلفة/تسجيل موظف: نقدًا من الخزينة أو على حساب محدد أو ضمن المرتب.
    /// حارس دخول لطريقة «ضمن المرتب»: حساب البند مطلوب قبل إنشاء صف التسوية —
    /// فصفٌ بلا حساب بند لا يمكن ترحيله أبداً عند ترحيل الدورة؛ وإن كان البند
    /// خصماً لزم أيضاً الافتراضي payroll_deductions_payable (الطرف المقابل الحي
    /// عند الترحيل) قبل إنشاء الصف، لا وقت الترحيل. الطريقتان الأخريان بلا
    /// افتراضي ترحيل (خزينة/حساب يُحدَّد في الطلب) فيفحصهما المستودع.
    /// استثناء واحد يعكس آلية الحل الحي (فخ 0260): بند خصم مزروع بلا حساب مخزّن
    /// (LOAN/PENALTY/ABSENCE_DEDUCTION) يُحلّ حياً في المستودع من الافتراضيات
    /// ويُشفى مخزنه — فيُسمح به هنا إن وُجد الحساب الحي، ويُرفض فقط عند غياب
    /// الافتراضيات نفسها.</summary>
    public async Task<EmployeeAdvanceSettlement> SettleAsync(ActorContext actor,
        EmployeeAdvanceSettlementInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        if (input.EmployeeId is { } settleEmployee && settleEmployee != Guid.Empty)
            await EnsureEmployeeVisibleAsync(actor, settleEmployee, ct);
        if (input.AdvanceId is { } settleAdvance && settleAdvance != Guid.Empty
            && await _repo.GetAsync(settleAdvance, ct) is { } settleCurrent)
            await EnsureEmployeeVisibleAsync(actor, settleCurrent.EmployeeId, ct);
        if (string.Equals(input.Method, EmployeeAdvanceSettlementMethods.Payroll,
                StringComparison.OrdinalIgnoreCase)
            && input.PayrollItemId is { } itemId && itemId != Guid.Empty)
        {
            var item = (await _configuration.ListItemsAsync(false, ct))
                .FirstOrDefault(x => x.Id == itemId)
                ?? throw new ValidationAppException("validation.payroll_item_required");
            if (item.AccountId is null || item.AccountId == Guid.Empty)
            {
                var liveResolvable = PayrollLiveDeductionItemCodes.Codes.Contains(item.Code)
                    && await HasLiveDeductionAccountAsync(ct);
                if (!liveResolvable)
                    throw new ValidationAppException("validation.payroll_settlement_item_account",
                        new Dictionary<string, string> { ["item"] = item.Code });
            }
            if (string.Equals(item.Nature, PayrollItemNatures.Deduction,
                    StringComparison.OrdinalIgnoreCase))
                await RequireDefaultAsync(PostingKeys.PayrollDeductionsPayable, "payroll", ct);
        }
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

    /// <summary>إلغاء تسوية «ضمن المرتب» ما دامت دورتها غير مرحّلة، بصلاحية
    /// إنشاء التسوية نفسها على شاشة السلف: يعود المبلغ متبقيًا على السلفة
    /// لتسويته نقدًا أو على حساب، بلا مساس بقيد الصرف أو الشفت أو الخزينة.</summary>
    public async Task<EmployeeAdvanceSettlement> CancelPayrollSettlementAsync(ActorContext actor,
        Guid settlementId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
        var settlement = await _repo.CancelPayrollSettlementAsync(settlementId, actor.UserId, ct);
        BranchScope.Ensure(actor, settlement.BranchId);
        if (settlement.EmployeeId is { } employeeId)
            await EnsureEmployeeVisibleAsync(actor, employeeId, ct);
        await _audit.WriteAsync(actor, "employee_advance_settlements", settlement.Id.ToString(),
            "DELETE", new
            {
                settlement.DocNo, settlement.AdvanceId, settlement.SourceLineId,
                settlement.EmployeeId, settlement.Amount, settlement.Method
            }, null, ct);
        return settlement;
    }

    /// <summary>إنشاء خطة تقسيط للسلفة (أقساط شهرية/دورية).</summary>
    public async Task<IReadOnlyList<EmployeeAdvanceInstallment>> CreatePlanAsync(
        ActorContext actor, EmployeeAdvancePlanInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct: ct);
        if (await _repo.GetAsync(input.AdvanceId, ct) is { } planCurrent)
            await EnsureEmployeeVisibleAsync(actor, planCurrent.EmployeeId, ct);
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
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
        return await _repo.ListLinkedAccountsAsync(ct);
    }

    /// <summary>ربط حساب سلف/علاج بالشاشة (اختياريًا لموظف محدد) — 0227.</summary>
    public async Task<EmployeeAdvanceLinkedAccount> AddLinkedAccountAsync(ActorContext actor,
        EmployeeAdvanceLinkedAccountInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Edit, ct: ct);
        if (input.EmployeeId is { } linkedEmployee && linkedEmployee != Guid.Empty)
            await EnsureEmployeeVisibleAsync(actor, linkedEmployee, ct);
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

    /// <summary>
    /// بنود الخصم المزروعة القابلة للحل الحي — انظر
    /// <c>PayrollLiveDeductionItemCodes</c> (مصدر حقيقة واحد) ونفس ترتيب
    /// COALESCE في 0239/0240/0253: payroll_deductions_payable وإلا payroll_payable.
    /// </summary>

    /// <summary>هل يوجد حساب حي لبنود الخصم المزروعة (أحد الافتراضيين مربوط)؟</summary>
    private async Task<bool> HasLiveDeductionAccountAsync(CancellationToken ct)
    {
        var defaults = await _settings.ListDefaultsAsync(ct);
        return defaults.Any(d => d.AccountId.HasValue &&
            (string.Equals(d.SettingKey, PostingKeys.PayrollDeductionsPayable,
                 StringComparison.OrdinalIgnoreCase)
             || string.Equals(d.SettingKey, PostingKeys.PayrollPayable,
                 StringComparison.OrdinalIgnoreCase)));
    }
}
