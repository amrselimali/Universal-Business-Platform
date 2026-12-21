using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// مرتجعات مشتريات من شاشة مصروفات التشغيل: مرتبطة بفاتورة شراء أصلية، تُحفظ مسودة،
/// وتُرحَّل مع ترحيل الشفت (مخزون صادر + قيد + خصم مورد أو استرداد خزينة).
/// </summary>
public sealed class PurchaseReturnService
{
    private readonly IPurchaseReturnRepository _returns;
    private readonly ITreasuryRepository _treasury;
    private readonly ISettingsService _settings;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly BuiltinExpenseButtonService? _builtin;

    public PurchaseReturnService(IPurchaseReturnRepository returns, ITreasuryRepository treasury,
        ISettingsService settings, PermissionService permissions, AuditService audit,
        BuiltinExpenseButtonService? builtin = null)
    {
        _returns = returns;
        _treasury = treasury;
        _settings = settings;
        _permissions = permissions;
        _audit = audit; _builtin = builtin;
    }

    public async Task<IReadOnlyList<PurchaseReturn>> ListAsync(ActorContext actor,
        Guid? branchId, Guid? supplierId, string? status, DateTime? from = null,
        DateTime? to = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.View,
            ct: ct);
        var scoped = branchId ?? actor.CurrentBranchId ?? actor.AllowedBranchIds.FirstOrDefault();
        if (scoped == Guid.Empty) return Array.Empty<PurchaseReturn>();
        BranchScope.Ensure(actor, scoped);
        var rows = await _returns.ListAsync(scoped, supplierId, status, from, to, 200, ct);
        // نفس تقنيع عمودي الحالة والإجراءات في جدول الشاشة الموحّد (0342).
        var showStatus = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseStatusColumn, ct);
        var showActions = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseActionsColumn, ct);
        foreach (var row in rows)
        {
            if (!showActions) row.JournalEntryId = null;
            if (!showStatus && !showActions) row.Status = "";
        }
        return rows;
    }

    public async Task<IReadOnlyList<PurchaseReturnInvoiceOption>> ListInvoicesAsync(
        ActorContext actor, Guid branchId, Guid supplierId, string? search,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _returns.ListInvoicesAsync(branchId, supplierId, search, ct);
    }

    public async Task<IReadOnlyList<OperatingExpenseStockLineOption>>
        ListOperatingExpenseStockLinesAsync(ActorContext actor, Guid branchId, string? search,
            CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _returns.ListOperatingExpenseStockLinesAsync(branchId, search, ct);
    }

    public async Task<PurchaseReturn> CreateAsync(ActorContext actor, PurchaseReturnInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (_builtin is not null)
        {
            await _builtin.EnsureShownAsync(actor, BuiltinExpenseButtons.PurchaseReturn, ct);
            input.SourceType = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.PurchaseReturn, "source_type", input.SourceType, ct)
                ?? input.SourceType;
            input.SupplierId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.PurchaseReturn, "supplier", input.SupplierId, ct)
                ?? input.SupplierId;
            input.DocDate = await _builtin.ResolveDateAsync(actor,
                BuiltinExpenseButtons.PurchaseReturn, "date", input.DocDate, ct);
            input.ReturnMethod = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.PurchaseReturn, "method", input.ReturnMethod, ct)
                ?? input.ReturnMethod;
            input.TreasuryId = await _builtin.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.PurchaseReturn, "treasury", input.TreasuryId, ct);
            input.Notes = await _builtin.ResolveTextAsync(actor,
                BuiltinExpenseButtons.PurchaseReturn, "notes", input.Notes, ct);
            foreach (var line in input.Lines)
                line.Quantity = await _builtin.ResolveDecimalAsync(actor,
                    BuiltinExpenseButtons.PurchaseReturn, "return_quantity",
                    line.Quantity, ct);
        }
        var id = Guid.CreateVersion7();
        try { await _returns.CreateAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        var created = await _returns.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "purchase_returns", id.ToString(), "INSERT", null, created,
            ct);
        return created;
    }

    public async Task<PurchaseReturn> PostAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        var existing = await _returns.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Post,
            ct: ct);
        BranchScope.Ensure(actor, existing.BranchId);
        if (!existing.IsDraft)
            throw new ValidationAppException("validation.document_not_draft");
        var settings = await _settings.GetAsync(ct);
        try { await _returns.PostAsync(id, actor.UserId, settings.AllowNegativeStock, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        var posted = await _returns.GetAsync(id, ct) ?? throw new NotFoundAppException();
        if (posted.VoucherId is { } voucherId)
            await _treasury.PostVoucherAsync(voucherId, actor.UserId, ct);
        await _audit.WriteAsync(actor, "purchase_returns", id.ToString(), "UPDATE",
            new { status = existing.Status }, new { status = posted.Status, posted.DocNo }, ct);
        return posted;
    }

    /// <summary>يُستدعى من ترحيل الشفت: ترحيل كل مرتجعات الشفت المسودة.</summary>
    public async Task<int> PostDraftsForShiftAsync(ActorContext actor, Guid shiftId,
        CancellationToken ct = default)
    {
        var ids = await _returns.ListDraftIdsForShiftAsync(shiftId, ct);
        var count = 0;
        foreach (var id in ids)
        {
            var current = await _returns.GetAsync(id, ct);
            if (current is null || !current.IsDraft) continue;
            var settings = await _settings.GetAsync(ct);
            await _returns.PostAsync(id, actor.UserId, settings.AllowNegativeStock, ct);
            var posted = await _returns.GetAsync(id, ct);
            if (posted?.VoucherId is { } voucherId)
                await _treasury.PostVoucherAsync(voucherId, actor.UserId, ct);
            await _audit.WriteAsync(actor, "purchase_returns", id.ToString(), "UPDATE",
                new { status = PurchaseReturnStatuses.Draft },
                new { status = PurchaseReturnStatuses.Posted }, ct);
            count++;
        }
        return count;
    }
}