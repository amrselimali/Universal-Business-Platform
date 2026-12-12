using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>تسويات الحجوزات والعمولات والأعمار ومركز الترحيل (4F).</summary>
public sealed class SalesFinanceService
{
    private readonly ISalesFinanceRepository _finance;
    private readonly ICommercialDocumentRepository _documents;
    private readonly IAccountingReportRepository _reports;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public SalesFinanceService(ISalesFinanceRepository finance,
        ICommercialDocumentRepository documents, IAccountingReportRepository reports,
        PermissionService permissions, AuditService audit)
    {
        _finance = finance; _documents = documents; _reports = reports;
        _permissions = permissions; _audit = audit;
    }

    public async Task<IReadOnlyList<Settlement>> ListSettlementsAsync(ActorContext actor,
        Guid? branchId, string? status, int limit = 100, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements, ActionCodes.View,
            ct: ct);
        return await _finance.ListSettlementsAsync(BranchScope.Effective(actor, branchId), status, limit, ct);
    }

    /// <summary>الحجوزات المنتهية التي ما زال لها كمية غير مستهلكة.</summary>
    public async Task<IReadOnlyList<ExpiredBookingRow>> ListExpiredBookingsAsync(
        ActorContext actor, Guid? branchId, DateTime? asOf = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesExpiredBookings, ActionCodes.View,
            ct: ct);
        if (branchId is { } requested) BranchScope.Ensure(actor, requested);
        // إلغاء الفلتر لا يعرض كل الفروع لغير السوبر أدمن (يُقيَّد بفرع المستخدم) — 0096.
        if (!actor.IsSuperAdmin) branchId = BranchScope.Effective(actor, branchId);

        var branches = actor.IsSuperAdmin
            ? (branchId is { } b ? new[] { b } : Array.Empty<Guid>())
            : (branchId is { } b2 ? new[] { b2 } : actor.AllowedBranchIds.Distinct().ToArray());
        var allBranches = actor.IsSuperAdmin && branchId is null;
        return await _finance.ListExpiredBookingsAsync(branches, allBranches,
            asOf ?? DateTime.UtcNow, ct);
    }

    /// <summary>
    /// شاشة «تحصيلات مستحقة» — قراءة فقط: الخدمات المنفذة ولم تُسدد كلياً أو
    /// جزئياً، بنفس نطاق فرع الحجوزات المنتهية (غير السوبر أدمن مقيد بفروعه).
    /// </summary>
    public async Task<IReadOnlyList<DueCollectionRow>> ListDueCollectionsAsync(
        ActorContext actor, DueCollectionsFilter filter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesDueCollections,
            ActionCodes.View, ct: ct);
        var branchId = filter.BranchId;
        if (branchId is { } requested) BranchScope.Ensure(actor, requested);
        if (!actor.IsSuperAdmin) branchId = BranchScope.Effective(actor, branchId);

        var branches = actor.IsSuperAdmin
            ? (branchId is { } b ? new[] { b } : Array.Empty<Guid>())
            : (branchId is { } b2 ? new[] { b2 } : actor.AllowedBranchIds.Distinct().ToArray());
        var allBranches = actor.IsSuperAdmin && branchId is null;
        return await _finance.ListDueCollectionsAsync(branches, allBranches, filter, ct);
    }

    public async Task<Settlement> GetSettlementAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements, ActionCodes.View,
            ct: ct);
        return await _finance.GetSettlementAsync(id, ct) ?? throw new NotFoundAppException();
    }

    public async Task<Settlement> CreateSettlementAsync(ActorContext actor, SettlementInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        var id = Guid.CreateVersion7();
        try { await _finance.CreateSettlementAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var settlement = await _finance.GetSettlementAsync(id, ct)
                         ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "booking_settlements", id.ToString(), "INSERT", null,
            settlement, ct);
        return settlement;
    }

    public async Task<Settlement> ApproveSettlementAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements, ActionCodes.Approve,
            ct: ct);
        Settlement settlement;
        try { settlement = await _finance.ApproveSettlementAsync(id, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_settlements", id.ToString(), "UPDATE",
            null, new { settlement.ApprovedBy, settlement.ApprovedAt }, ct);
        return settlement;
    }

    public async Task<Settlement> PostSettlementAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        var existing = await _finance.GetSettlementAsync(id, ct) ?? throw new NotFoundAppException();
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements, ActionCodes.Post,
            ct: ct);
        if (!existing.IsDraft)
            throw new ValidationAppException("validation.settlement_not_draft");

        Settlement settlement;
        try { settlement = await _finance.PostSettlementAsync(id, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_settlements", id.ToString(), "UPDATE",
            new { status = CommercialStatuses.Draft },
            new { settlement.Status, settlement.DocNo, settlement.JournalEntryId }, ct);
        return settlement;
    }

    /// <summary>الأعمار الأربعة: عملاء، دفعات مقدمة، حجوزات، وموردون (المورد من 4B).</summary>
    public async Task<IReadOnlyList<AgingBucketRow>> AgingAsync(ActorContext actor, string kind,
        Guid? branchId, DateTime asOf, string? search = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AgingReport, ActionCodes.View, ct: ct);
        return kind switch
        {
            "advances" => await _finance.AdvancesAgingAsync(BranchScope.Effective(actor, branchId), asOf, search, ct),
            "bookings" => await _finance.BookingAgingAsync(BranchScope.Effective(actor, branchId), asOf, search, ct),
            "suppliers" => (await _documents.SupplierAgingAsync(BranchScope.Effective(actor, branchId), asOf, search, ct))
                .Select(r => new AgingBucketRow
                {
                    PartyId = r.SupplierId, PartyName = r.SupplierName, Current = r.Current,
                    Days30 = r.Days30, Days60 = r.Days60, Days90 = r.Days90, Over90 = r.Over90
                }).ToList(),
            _ => await _finance.CustomerAgingAsync(BranchScope.Effective(actor, branchId), asOf, search, ct)
        };
    }

    /// <summary>أعمار بالفاتورة: تفصيل كل فاتورة مفتوحة بعمرها.</summary>
    public async Task<IReadOnlyList<AgingInvoiceRow>> AgingInvoicesAsync(ActorContext actor,
        Guid? branchId, DateTime asOf, string? search = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AgingReport, ActionCodes.View, ct: ct);
        return await _finance.CustomerInvoiceAgingAsync(BranchScope.Effective(actor, branchId), asOf, search, ct);
    }

    /// <summary>أعمار بالكمية: كميات الحجوزات غير المنفذة وعمرها.</summary>
    public async Task<IReadOnlyList<AgingQuantityRow>> AgingQuantitiesAsync(ActorContext actor,
        Guid? branchId, DateTime asOf, string? search = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AgingReport, ActionCodes.View, ct: ct);
        return await _finance.BookingQuantityAgingAsync(BranchScope.Effective(actor, branchId), asOf, search, ct);
    }

    /// <summary>حسابات مرتبطة بمستندات مع تحليل فروق قيودها مقابل الأستاذ خلال فترة — 0080/0229.</summary>
    public async Task<IReadOnlyList<DocumentAccountRow>> DocumentAccountsAsync(ActorContext actor,
        Guid? branchId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        var branchIds = branchId is { } id
            ? new[] { id }
            : (actor.IsSuperAdmin ? Array.Empty<Guid>() : actor.AllowedBranchIds.ToArray());
        return await _reports.DocumentAccountsAsync(branchIds, from, to, ct);
    }

    /// <summary>تفاصيل فرق حساب: القيود اليدوية خلال الفترة — تُفتح بالضغط على الفرق.</summary>
    public async Task<ReconciliationDetail> DocumentAccountDetailAsync(ActorContext actor,
        Guid accountId, Guid? branchId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        var branchIds = branchId is { } id
            ? new[] { id }
            : (actor.IsSuperAdmin ? Array.Empty<Guid>() : actor.AllowedBranchIds.ToArray());
        return await _reports.GetDocumentAccountDetailAsync(accountId, branchIds, from, to, ct)
               ?? throw new NotFoundAppException();
    }

    public async Task<IReadOnlyList<UnpostedDocument>> ListUnpostedAsync(ActorContext actor,
        Guid? branchId, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter,
            ActionCodes.ViewUnposted, ct: ct);
        return await _finance.ListUnpostedAsync(BranchScope.Effective(actor, branchId), from, to,
            ct);
    }

    public async Task<IReadOnlyList<ReconciliationCheck>> ReconcileAsync(ActorContext actor,
        Guid? branchId, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.Reconcile,
            ct: ct);
        return await _finance.ReconcileAsync(BranchScope.Effective(actor, branchId), from, to, ct);
    }

    /// <summary>تفاصيل فرق مطابقة (مخزون/عملاء/موردون) — تُفتح بالضغط على الفرق.</summary>
    public async Task<ReconciliationDetail> CheckReconciliationDetailAsync(ActorContext actor,
        string key, Guid? branchId, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _finance.GetCheckReconciliationDetailAsync(key,
            BranchScope.Effective(actor, branchId), from, to, ct) ?? throw new NotFoundAppException();
    }

    /// <summary>اعتمادات فروق مركز الترحيل (لكل بُعد وفترة) — تُعرض كـ«معتمد» في الشاشة.</summary>
    public async Task<IReadOnlyList<DifferenceAcknowledgement>> ListDifferenceAcknowledgementsAsync(
        ActorContext actor, Guid? branchId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter, ActionCodes.View, ct: ct);
        return await _finance.ListDifferenceAcknowledgementsAsync(
            BranchScope.Effective(actor, branchId), ct);
    }

    /// <summary>اعتماد فرق: يُسجّل المبلغ المعتمد + السبب/الملاحظة + المستخدم والتاريخ — 0228.</summary>
    public async Task AcknowledgeDifferenceAsync(ActorContext actor, DifferenceAckInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter,
            ActionCodes.Reconcile, ct: ct);
        if (input.ScopeKind is not ("account" or "check" or "treasury") ||
            string.IsNullOrWhiteSpace(input.ScopeKey) || input.Difference == 0)
            throw new ValidationAppException("validation.required_fields");

        input.BranchId = BranchScope.Effective(actor, input.BranchId);
        await _finance.UpsertDifferenceAcknowledgementAsync(Guid.CreateVersion7(), input,
            actor.UserId, ct);
        await _audit.WriteAsync(actor, "posting_center_difference_acks", input.ScopeKey,
            "INSERT", null, input, ct);
    }

    /// <summary>إلغاء اعتماد فرق (يعود الفرق للظهور كتنبيه).</summary>
    public async Task<bool> ClearDifferenceAcknowledgementAsync(ActorContext actor,
        string scopeKind, string scopeKey, Guid? branchId, DateTime? from, DateTime? to,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PostingCenter,
            ActionCodes.Reconcile, ct: ct);
        var scoped = BranchScope.Effective(actor, branchId);
        var cleared = await _finance.ClearDifferenceAcknowledgementAsync(scopeKind, scopeKey,
            scoped, from, to, ct);
        if (cleared)
            await _audit.WriteAsync(actor, "posting_center_difference_acks", scopeKey, "DELETE",
                null, new { scopeKind, branchId = scoped, from, to }, ct);
        return cleared;
    }
}
