using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>صرف سلفة لموظف من المصروفات التشغيلية على حساب مختار — 0084.</summary>
public sealed partial class EmployeeAdvanceService
{
    private readonly IEmployeeAdvanceRepository _repo;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly IAccountingSettingsRepository _settings;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly BranchLinkGuard? _branchLinks;
    private readonly ISettingsService? _appSettings;
    private readonly BuiltinExpenseButtonService? _builtin;
    private readonly IPayrollFoundationRepository? _foundation;

    public EmployeeAdvanceService(IEmployeeAdvanceRepository repo, PermissionService permissions,
        AuditService audit, IAccountingSettingsRepository settings,
        IPayrollConfigurationRepository configuration,
        SeniorVisibilityGuard? seniorGuard = null, BranchLinkGuard? branchLinks = null,
        ISettingsService? appSettings = null, BuiltinExpenseButtonService? builtin = null,
        IPayrollFoundationRepository? foundation = null)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
        _settings = settings; _configuration = configuration; _seniorGuard = seniorGuard; _branchLinks = branchLinks; _appSettings = appSettings; _builtin = builtin;
        _foundation = foundation;
    }

    /// <summary>حارس الإدارة العليا (0326): اختيار موظف محجوب مباشرة يُرفض كأنه غير موجود.</summary>
    private async Task EnsureEmployeeVisibleAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (_seniorGuard is not null)
            await _seniorGuard.EnsureVisibleAsync(actor, employeeId, ct: ct);
    }

    /// <summary>
    /// حارس دخول: مفتاح ترحيل مطلوب مربوط بحساب — غيابه رفض صريح برمز التحقق
    /// المسمى <c>validation.posting_account_missing</c> الذي يسمّي المفتاح
    /// ({key}) قبل أي كتابة، بلا احتياطي صامت على حساب آخر.
    /// </summary>
    private async Task RequireDefaultAsync(string key, string module, CancellationToken ct)
    {
        var defaults = await _settings.ListDefaultsAsync(ct);
        if (!defaults.Any(d => string.Equals(d.SettingKey, key, StringComparison.OrdinalIgnoreCase)
                               && d.AccountId.HasValue))
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = module });
    }

    /// <summary>حارس دخول: أحد مفتاحي ترحيل على الأقل مربوط — وإلا رفض يسمّي الأول.</summary>
    private async Task RequireAnyDefaultAsync(string firstKey, string secondKey, string module,
        CancellationToken ct)
    {
        var defaults = await _settings.ListDefaultsAsync(ct);
        var has = defaults.Any(d => d.AccountId.HasValue &&
            (string.Equals(d.SettingKey, firstKey, StringComparison.OrdinalIgnoreCase)
             || string.Equals(d.SettingKey, secondKey, StringComparison.OrdinalIgnoreCase)));
        if (!has)
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = firstKey, ["module"] = module });
    }

    /// <summary>
    /// طلب سلفة جديد من المصروفات التشغيلية (مسودة — البند 8): يُنشأ الطلب
    /// بلا قيد، ويُعتمد ويُصرف لاحقاً من شاشة السلف عبر
    /// <c>ApproveAndDisburseAsync</c> — إلا إن كان وضع الاعتماد في السياسة
    /// 'immediate' (البند (أ)) فيُعتمد ويُصرف فوراً في نفس الخطوة.
    /// </summary>
    public async Task<EmployeeAdvance> CreateAsync(ActorContext actor, EmployeeAdvanceInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (_builtin is not null)
        {
            await _builtin.EnsureShownAsync(actor, BuiltinExpenseButtons.EmployeeAdvance, ct);
            input.BranchId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "branch", input.BranchId, ct)
                ?? input.BranchId;
            BranchScope.Ensure(actor, input.BranchId);
            input.EmployeeId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "employee", input.EmployeeId, ct)
                ?? input.EmployeeId;
            var source = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "source",
                input.CreditAccountId is not null ? "account" : "treasury", ct);
            input.CreditAccountId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "account", input.CreditAccountId, ct);
            input.TreasuryId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "treasury", input.TreasuryId, ct);
            if (source == "account") input.TreasuryId = Guid.Empty;
            else input.CreditAccountId = null;
            input.Amount = await _builtin.ResolveDecimalAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "amount", input.Amount, ct);
            input.DocDate = await _builtin.ResolveDateAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "date", input.DocDate, ct);
            input.RequestedInstallments = await _builtin.ResolveIntAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "installments",
                input.RequestedInstallments, ct);
            input.Notes = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.EmployeeAdvance, "notes", input.Notes, ct);
        }
        await EnsureEmployeeVisibleAsync(actor, input.EmployeeId, ct);
        if (_branchLinks is not null)
            await _branchLinks.EnsureEmployeeLinkedAsync(input.EmployeeId, input.BranchId, ct);
        return await CreateDraftAndMaybeDisburseAsync(actor, input,
            ScreenCodes.OperatingExpenses, ct);
    }

    /// <summary>
    /// سلفة زر «يخصم من موظف» (0368): مصدرها حساب المصروف نفسه لا خزينة،
    /// فلا أثر في أرصدة الخزائن، وتاريخها اليوم وقسطها واحد. الموظف مفعّل
    /// وخاضع لإدارة الوقت ومرتبط بالفرع، كقائمة الاختيار في الشاشة.
    /// </summary>
    public async Task<EmployeeAdvance> CreateForEmployeeDeductionAsync(
        ActorContext actor, EmployeeAdvanceInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (_builtin is not null)
            await _builtin.EnsureShownAsync(actor,
                BuiltinExpenseButtons.EmployeeDeduction, ct);
        await EnsureEmployeeVisibleAsync(actor, input.EmployeeId, ct);
        if (_branchLinks is not null)
            await _branchLinks.EnsureEmployeeLinkedAsync(input.EmployeeId,
                input.BranchId, ct);
        if (_foundation is not null)
        {
            var profile = await _foundation.GetProfileAsync(input.EmployeeId, ct);
            if (profile is not { TimeManagementEnabled: true })
                throw new ValidationAppException("validation.required_fields");
        }
        input.TreasuryId = Guid.Empty;
        input.DocDate = DateTime.Today;
        input.RequestedInstallments = 1;
        input.PostImmediately = false;
        return await CreateDraftAndMaybeDisburseAsync(actor, input,
            ScreenCodes.OperatingExpenses, ct, normalizeControlled: false);
    }

    /// <summary>
    /// تطبيع حقول السلفة حسب صلاحية التحكم (<see cref="ActionCodes.AdvanceSourceControl"/>):
    /// بلا الصلاحية **لا يُقبل مصدر حساب** (خزينة الفرع فقط)، ويُثبَّت تاريخ المستند على
    /// **يوم التسجيل**، وعدد الأقساط على **1** — بغض النظر عمّا وصل من الواجهة — 0280.
    /// </summary>
    public static void NormalizeControlledFields(EmployeeAdvanceInput input, bool canControl)
    {
        if (canControl) return;
        input.CreditAccountId = null;
        if (input.TreasuryId is not { } treasury || treasury == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        input.DocDate = DateTime.Today;
        input.RequestedInstallments = 1;
    }

    public async Task<IReadOnlyList<EmployeeAdvance>> ListAsync(ActorContext actor, Guid branchId,
        DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.View,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        if (_seniorGuard is not null) await _seniorGuard.ResolveAsync(actor, ct);
        return await _repo.ListAsync(branchId, from, to, 200, ct);
    }
}
