using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>الخزائن وطرق الدفع والسندات والشفتات: صلاحيات + تحقق + تدقيق.</summary>
public sealed partial class TreasuryService
{
    private readonly ITreasuryRepository _treasury;
    private readonly IAccountRepository _accounts;
    private readonly IPartnerRepository _partners;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly IDisplayFormatter _formatter;
    private readonly PurchaseReturnService _purchaseReturns;
    private readonly IBookingExecutionRepository _executions;
    private readonly ISettingsService _settings;
    private readonly BuiltinExpenseButtonService? _builtin;

    public TreasuryService(ITreasuryRepository treasury, IAccountRepository accounts,
        IPartnerRepository partners, PermissionService permissions, AuditService audit,
        IDisplayFormatter formatter, PurchaseReturnService purchaseReturns,
        IBookingExecutionRepository executions, ISettingsService settings,
        BuiltinExpenseButtonService? builtin = null)
    {
        _treasury = treasury; _accounts = accounts; _partners = partners;
        _permissions = permissions; _audit = audit; _formatter = formatter;
        _purchaseReturns = purchaseReturns; _executions = executions; _settings = settings; _builtin = builtin;
    }

    private static bool IsTreasuryType(string value) =>
        value is TreasuryTypes.Cash or TreasuryTypes.Bank or TreasuryTypes.Wallet;

    private static bool IsMethodType(string value) =>
        value is PaymentMethodTypes.Cash or PaymentMethodTypes.Card
            or PaymentMethodTypes.Wallet or PaymentMethodTypes.Cheque
            or PaymentMethodTypes.Transfer;

    public async Task<IReadOnlyList<Treasury>> ListTreasuriesAsync(ActorContext actor,
        Guid? branchId, bool includeArchived = false, CancellationToken ct = default,
        bool excludePayrollOnly = false)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.View, ct: ct);
        if (branchId is { } selected)
        {
            BranchScope.Ensure(actor, selected);
            return FilterPayrollOnly(
                await _treasury.ListTreasuriesAsync(selected, includeArchived, ct), excludePayrollOnly);
        }
        if (actor.IsAdmin) return FilterPayrollOnly(
            await _treasury.ListTreasuriesAsync(null, includeArchived, ct), excludePayrollOnly);

        // غير المدير بلا فلتر: كل فروعه المصرح بها + خزائن الشركة (بلا تكرار).
        var scoped = new Dictionary<Guid, Treasury>();
        foreach (var allowed in actor.AllowedBranchIds)
            foreach (var treasury in await _treasury.ListTreasuriesAsync(allowed, includeArchived, ct))
                scoped[treasury.Id] = treasury;
        return FilterPayrollOnly(scoped.Values
            .OrderByDescending(t => t.IsCompanyWide)
            .ThenBy(t => t.Code)
            .ToList(), excludePayrollOnly);
    }

    // 0375 — استبعاد خزائن «للمرتبات فقط» من قوائم السندات عند الطلب.
    private static IReadOnlyList<Treasury> FilterPayrollOnly(
        IReadOnlyList<Treasury> treasuries, bool exclude) =>
        exclude ? treasuries.Where(t => !t.PayrollOnly).ToList() : treasuries;

    public async Task<Treasury> CreateTreasuryAsync(ActorContext actor, TreasuryInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.Create, ct: ct);
        if (input.BranchId == Guid.Empty)
            throw new ValidationAppException("validation.branch_required");
        BranchScope.Ensure(actor, input.BranchId);
        if (input.IsCompanyWide && !actor.IsAdmin)
            throw new ForbiddenException("error.company_scope_admin_only");
        if (string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.NameAr) ||
            input.AccountId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (!IsTreasuryType(input.TreasuryType))
            throw new ValidationAppException("validation.treasury_type");
        if (input.OpeningBalance < 0)
            throw new ValidationAppException("validation.opening_balance");
        if (input.CollectionFeePercent is < 0 or > 100 || input.ProviderFeePercent is < 0 or > 100
            || input.ProviderFeeAmount < 0)
            throw new ValidationAppException("validation.payment_fee");
        // 0238 — الفروع الإضافية: الشركة كلها بلا روابط، والفرع المالك ليس منها،
        // ويجب أن تكون كلها ضمن نطاق المستخدم.
        input.LinkedBranchIds = input.IsCompanyWide
            ? Array.Empty<Guid>()
            : input.LinkedBranchIds.Where(b => b != Guid.Empty && b != input.BranchId)
                .Distinct().ToList();
        BranchScope.EnsureAll(actor, input.LinkedBranchIds);
        if (input.ProviderFeeAccountId is { } feeAccountId)
        {
            var postable = await _accounts.ListPostableAsync(ct);
            if (postable.All(a => a.Id != feeAccountId))
                throw new ValidationAppException("validation.account_not_postable");
        }

        var id = Guid.CreateVersion7();
        try
        {
            await _treasury.CreateTreasuryAsync(id, input, actor.UserId, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "treasuries", id.ToString(), "INSERT", null, input, ct);
        return (await _treasury.ListTreasuriesAsync(input.BranchId, ct)).First(t => t.Id == id);
    }

    public async Task<IReadOnlyList<TreasuryMethod>> ListMethodsAsync(ActorContext actor,
        Guid treasuryId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.View, ct: ct);
        return await _treasury.ListMethodsAsync(treasuryId, ct);
    }

    /// <summary>طرق التحصيل المكوَّدة في خزائن الفرع، تُقرأ من شاشة POS بصلاحية البيع.</summary>
    public async Task<IReadOnlyList<TreasuryMethod>> ListBranchMethodsAsync(ActorContext actor,
        Guid branchId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.View, ct: ct);
        BranchScope.Ensure(actor, branchId);
        return (await _treasury.ListBranchMethodsAsync(branchId, ct))
            .Where(m => !m.PayrollOnly).ToList();
    }

    public async Task<TreasuryMethod> CreateMethodAsync(ActorContext actor,
        TreasuryMethodInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.ManageMethods,
            ct: ct);
        await ValidateMethodAsync(input, ct);

        var id = Guid.CreateVersion7();
        try
        {
            await _treasury.CreateMethodAsync(id, input, actor.UserId, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "treasury_methods", id.ToString(), "INSERT", null, input, ct);
        return (await _treasury.ListMethodsAsync(input.TreasuryId, ct)).First(m => m.Id == id);
    }

    /// <summary>تعديل طريقة دفع مسجّلة (تظهر بها زر تعديل في شاشة الخزائن) — 0075.</summary>
    public async Task<TreasuryMethod> UpdateMethodAsync(ActorContext actor, Guid id,
        TreasuryMethodInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.ManageMethods,
            ct: ct);
        await ValidateMethodAsync(input, ct);

        try
        {
            if (!await _treasury.UpdateMethodAsync(id, input, ct))
                throw new NotFoundAppException();
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "treasury_methods", id.ToString(), "UPDATE", null, input, ct);
        return (await _treasury.ListMethodsAsync(input.TreasuryId, ct)).First(m => m.Id == id);
    }

    /// <summary>تفعيل/إيقاف «يتم متابعتها في الشفت» لطريقة دفع — 0075.</summary>
    public async Task SetMethodFollowInShiftAsync(ActorContext actor, Guid id, bool followInShift,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.ManageMethods,
            ct: ct);
        if (!await _treasury.SetMethodFollowInShiftAsync(id, followInShift, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "treasury_methods", id.ToString(), "UPDATE", null,
            new { follow_in_shift = followInShift }, ct);
    }

    private async Task ValidateMethodAsync(TreasuryMethodInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.NameAr) ||
            input.TreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (!IsMethodType(input.MethodType))
            throw new ValidationAppException("validation.method_type");
        if (input.MethodType != PaymentMethodTypes.Cash && input.ClearingAccountId is null)
            throw new ValidationAppException("validation.clearing_account_required");
        if (input.FeePercent is < 0 or > 100 || input.FeeFixed < 0)
            throw new ValidationAppException("validation.payment_fee");
        if (input.FeeAccountId is { } feeAccountId)
        {
            var postable = await _accounts.ListPostableAsync(ct);
            if (postable.All(a => a.Id != feeAccountId))
                throw new ValidationAppException("validation.account_not_postable");
        }
    }

    /// <summary>حساب زيادة/عجز الخزينة عند اعتماد المحاسب (بديل الافتراضي العام) — 0076.</summary>
    public async Task SetTreasuryOverShortAccountAsync(ActorContext actor, Guid treasuryId,
        Guid? accountId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.ManageMethods,
            ct: ct);
        if (accountId is { } id)
        {
            var postable = await _accounts.ListPostableAsync(ct);
            if (postable.All(a => a.Id != id))
                throw new ValidationAppException("validation.account_not_postable");
        }
        if (!await _treasury.SetTreasuryOverShortAccountAsync(treasuryId, accountId, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "treasuries", treasuryId.ToString(), "UPDATE", null,
            new { over_short_account_id = accountId }, ct);
    }

    /// <summary>نسبة عمولة التحصيل وحساب ترحيلها (0081).</summary>
    public async Task SetCollectionFeeAsync(ActorContext actor, Guid treasuryId, decimal percent,
        Guid? accountId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Treasuries, ActionCodes.ManageMethods,
            ct: ct);
        if (percent is < 0 or > 100)
            throw new ValidationAppException("validation.payment_fee");
        if (accountId is { } id)
        {
            var postable = await _accounts.ListPostableAsync(ct);
            if (postable.All(a => a.Id != id))
                throw new ValidationAppException("validation.account_not_postable");
        }
        if (!await _treasury.SetCollectionFeeAsync(treasuryId, percent, accountId, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "treasuries", treasuryId.ToString(), "UPDATE", null,
            new { collection_fee_percent = percent, collection_fee_account_id = accountId }, ct);
    }

    /// <summary>تسليم نقدية من خزينة إلى حساب وسيط لنقدية الفرع (0080).</summary>
    public async Task<Guid> CreateCashHandoverAsync(ActorContext actor, CashHandoverInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (input.MissedShiftId is not null)
        {
            // عملية فائتة (0382): اعتماد المراجعة زائد إنشاء النوع، وسبب إلزامي.
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Approve, ct: ct);
            if (string.IsNullOrWhiteSpace(input.MissedReason))
                throw new ValidationAppException("validation.missed_reason_required");
        }
        // زر «تسليم نقدية» مطفي من الإعدادات لا يمنع التسليم الفائت من
        // حوار العملية الفائتة، كما في المصروف الفائت (0380).
        if (_builtin is not null && input.MissedShiftId is null)
        {
            await _builtin.EnsureShownAsync(actor, BuiltinExpenseButtons.CashHandover, ct);
            input.TreasuryId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.CashHandover, "treasury", input.TreasuryId, ct)
                ?? input.TreasuryId;
            input.Amount = await _builtin.ResolveDecimalAsync(actor,
                BuiltinExpenseButtons.CashHandover, "amount", input.Amount, ct);
            input.CommissionAmount = await _builtin.ResolveDecimalAsync(actor,
                BuiltinExpenseButtons.CashHandover, "commission", input.CommissionAmount, ct);
            input.Notes = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.CashHandover, "notes", input.Notes, ct);
        }
        var id = Guid.CreateVersion7();
        try { await _treasury.CreateCashHandoverAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "cash_handovers", id.ToString(), "INSERT", null,
            input.MissedShiftId is null ? input
                : new { handover = input, missedShiftId = input.MissedShiftId,
                        missedReason = input.MissedReason!.Trim() }, ct);
        if (input.MissedShiftId is { } missedShiftId)
            await _treasury.RefreshReviewEditSnapshotAsync(missedShiftId,
                $"إضافة عملية فائتة: {input.MissedReason!.Trim()}", actor.UserId, ct);
        return id;
    }

    /// <summary>تحويل بين خزينتين من مصروفات التشغيل بصلاحية مستقلة
    /// «تحويل بين الخزائن» (0363): مسودة فورية الأثر ترحّل مع اعتماد الشفت.</summary>
    public async Task<Guid> CreateTreasuryTransferAsync(ActorContext actor,
        TreasuryTransferInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.TreasuryTransfer, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (_builtin is not null)
        {
            await _builtin.EnsureShownAsync(actor,
                BuiltinExpenseButtons.TreasuryTransfer, ct);
            input.BranchId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.TreasuryTransfer, "branch",
                input.BranchId, ct) ?? input.BranchId;
            BranchScope.Ensure(actor, input.BranchId);
            input.FromTreasuryId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.TreasuryTransfer, "from_treasury",
                input.FromTreasuryId, ct) ?? input.FromTreasuryId;
            input.ToTreasuryId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.TreasuryTransfer, "to_treasury",
                input.ToTreasuryId, ct) ?? input.ToTreasuryId;
            input.Amount = await _builtin.ResolveDecimalAsync(actor,
                BuiltinExpenseButtons.TreasuryTransfer, "amount", input.Amount, ct);
            input.Notes = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.TreasuryTransfer, "notes", input.Notes, ct);
        }
        var id = Guid.CreateVersion7();
        try { await _treasury.CreateTreasuryTransferAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "vouchers", id.ToString(), "INSERT", null, input, ct);
        return id;
    }

    /// <summary>حسابات الترحيل المتاحة لشاشات الخزينة (بدون اشتراط صلاحية شاشة الحسابات).</summary>
    public async Task<IReadOnlyList<Account>> PostableAccountsAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireAnyTreasuryViewAsync(actor, ct);
        return await _accounts.ListPostableAsync(ct);
    }

    /// <summary>عملاء أو موردون لقائمة اختيار الطرف في السند (C/S).</summary>
    public async Task<IReadOnlyList<Partner>> ListPartiesAsync(ActorContext actor, string partyType,
        CancellationToken ct = default)
    {
        await RequireAnyTreasuryViewAsync(actor, ct);
        var kind = partyType == "S" ? PartnerKind.Supplier : PartnerKind.Customer;
        var page = await _partners.ListAsync(kind, new PageRequest { Page = 1, PageSize = 200 },
            null, actor.IsAdmin ? null : actor.AllowedBranchIds, ct);
        return page.Items;
    }

    private async Task RequireAnyTreasuryViewAsync(ActorContext actor, CancellationToken ct)
    {
        var allowed = await _permissions.HasAsync(actor, ScreenCodes.Treasuries, ActionCodes.View, ct)
                   || await _permissions.HasAsync(actor, ScreenCodes.TreasuryVouchers,
                       ActionCodes.View, ct)
                   || await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                       ActionCodes.View, ct);
        if (!allowed) throw new ForbiddenException();
    }
}
