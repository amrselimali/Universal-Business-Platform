using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تسوية حساب عميل للخدمات المحجوزة: شاشة التسوية + استهلاك المتبقي + إيصال وقيد مسودة.
/// لا تُرحّل القيود إلى الأستاذ إلا عند ترحيل السند أو اعتماد الشفت.
/// </summary>
public sealed class BookingSettlementService
{
    private readonly IBookingSettlementRepository _settlements;
    private readonly ITreasuryRepository _treasuries;
    private readonly IItemRepository _items;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public BookingSettlementService(IBookingSettlementRepository settlements,
        ITreasuryRepository treasuries, IItemRepository items, PermissionService permissions,
        AuditService audit)
    {
        _settlements = settlements; _treasuries = treasuries; _items = items;
        _permissions = permissions; _audit = audit;
    }

    public async Task<IReadOnlyList<ItemOption>> ListServicesAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SettleAccount, ct: ct);
        return (await _items.ListServiceOptionsAsync(null, 500,
            BranchScope.Effective(actor, null), ct)).ToList();
    }

    public async Task<BookingSettlementSheet?> GetSheetAsync(ActorContext actor, Guid branchId,
        Guid customerId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SettleAccount, ct: ct);
        BranchScope.Ensure(actor, branchId);
        var sheet = await _settlements.GetSheetAsync(branchId, customerId, ct);
        if (sheet is not null)
        {
            sheet.CanUseUnallocatedAdvance =
                await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                    ActionCodes.UnallocatedAdvanceUse, ct)
                || await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                    ActionCodes.UnallocatedAdvanceUse, ct);
            sheet.CanRefundUnallocatedAdvance =
                await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                    ActionCodes.UnallocatedAdvanceRefund, ct);
            sheet.CanDepositUnallocatedAdvance =
                await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                    ActionCodes.UnallocatedAdvanceDeposit, ct)
                || await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                    ActionCodes.UnallocatedAdvanceDeposit, ct);
        }
        return sheet;
    }

    public async Task<IReadOnlyList<Treasury>> ListTreasuriesAsync(ActorContext actor,
        Guid branchId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SettleAccount, ct: ct);
        BranchScope.Ensure(actor, branchId);
        return (await _treasuries.ListTreasuriesAsync(branchId, ct))
            .Where(t => t.IsActive && !t.PayrollOnly).ToList();
    }

    public async Task<BookingSettlementResult> SettleAsync(ActorContext actor,
        BookingSettlementInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SettleAccount, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        // تحويل لفرع آخر يشترط صلاحية التسوية ونطاق الفرعين معًا — 0379.
        if (string.Equals(input.SettlementType,
                BookingSettlementTypes.BranchTransfer,
                StringComparison.OrdinalIgnoreCase))
            BranchScope.Ensure(actor, input.TargetBranchId);
        // تحويل التسوية إلى دفعة مقدمة غير مخصصة بصلاحية الإيداع الحالية — 0365.
        if (string.Equals(input.SettlementType,
                BookingSettlementTypes.UnallocatedAdvance,
                StringComparison.OrdinalIgnoreCase) &&
            !await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                ActionCodes.UnallocatedAdvanceDeposit, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceDeposit, ct))
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceDeposit, ct: ct);
        if (input.UnallocatedAdvanceUseAmount > 0 &&
            !await _permissions.HasAsync(actor, ScreenCodes.Reservations,
                ActionCodes.UnallocatedAdvanceUse, ct) &&
            !await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceUse, ct))
            await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
                ActionCodes.UnallocatedAdvanceUse, ct: ct);

        var settlementId = Guid.CreateVersion7();
        var voucherId = Guid.CreateVersion7();
        try
        {
            var result = await _settlements.CreateAsync(settlementId, voucherId, input,
                actor.UserId, ct);
            await _audit.WriteAsync(actor, "booking_settlements", settlementId.ToString(),
                "INSERT", null, new
                {
                    input.CustomerId, input.TreasuryId, input.AccountId, input.SettlementType,
                    input.TargetBranchId, input.TargetCustomerId,
                    input.TransferUnallocatedAdvanceAmount,
                    input.DeferDifference, result.TotalRefund,
                    result.UnallocatedAdvanceUseAmount,
                    result.TotalSettledQty, result.LinesCount, result.VoucherId,
                    result.NewBookingId, result.NewBookingNo
                }, ct);
            return result;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    /// <summary>استرداد نقدي من دفعة مقدمة غير مخصصة بصلاحية مستقلة — 0361.</summary>
    public async Task<UnallocatedAdvanceRefundResult> RefundUnallocatedAdvanceAsync(
        ActorContext actor, UnallocatedAdvanceRefundInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SettleAccount, ct: ct);
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.UnallocatedAdvanceRefund, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        try
        {
            var result = await _settlements.RefundUnallocatedAdvanceAsync(
                Guid.CreateVersion7(), input, actor.UserId, ct);
            await _audit.WriteAsync(actor, "customer_unallocated_advance_movements",
                result.VoucherId.ToString(), "INSERT", null, new
                {
                    input.BranchId, input.CustomerId, input.TreasuryId,
                    result.Amount, result.RemainingBalance
                }, ct);
            return result;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    /// <summary>معاينة إصلاح تخصيص فرق تسويات شراء خدمة أخرى القديمة — 0323.</summary>
    public async Task<IReadOnlyList<SettlementDifferenceRepairRow>>
        PreviewDifferenceRepairAsync(ActorContext actor, Guid? branchId,
            CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements,
            ActionCodes.RepairSettlementDifference, ct: ct);
        var (branchIds, allBranches) = DifferenceRepairBranchScope(actor, branchId);
        return await _treasuries.PreviewSettlementDifferenceRepairAsync(
            branchIds, allBranches, branchId, ct);
    }

    public async Task<SettlementDifferenceRepairResult> ApplyDifferenceRepairAsync(
        ActorContext actor, Guid? branchId,
        IReadOnlyCollection<Guid> settlementIds, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SalesSettlements,
            ActionCodes.RepairSettlementDifference, ct: ct);
        var (branchIds, allBranches) = DifferenceRepairBranchScope(actor, branchId);
        var result = await _treasuries.ApplySettlementDifferenceRepairAsync(
            branchIds, allBranches, branchId, settlementIds, actor.UserId, ct);
        await _audit.WriteAsync(actor, "customer_account_settlements",
            branchId?.ToString() ?? "all_authorized_branches", "UPDATE", null,
            new { result.SettlementsApplied, result.AllocatedAmount,
                  result.Exceptions, settlementIds }, ct);
        return result;
    }

    private static (IReadOnlyCollection<Guid> BranchIds, bool AllBranches)
        DifferenceRepairBranchScope(ActorContext actor, Guid? branchId)
    {
        if (branchId is { } id && id != Guid.Empty)
        {
            BranchScope.Ensure(actor, id);
            return (new[] { id }, false);
        }
        if (actor.IsSuperAdmin) return (Array.Empty<Guid>(), true);
        var entitled = actor.AllBranchIds.Count > 0
            ? actor.AllBranchIds : actor.AllowedBranchIds;
        return (entitled.Distinct().ToArray(), false);
    }
}
