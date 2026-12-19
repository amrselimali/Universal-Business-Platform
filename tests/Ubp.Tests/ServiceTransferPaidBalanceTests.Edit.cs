using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>تعديل/حذف مسودة التحويل وعكس المرحّل وصلاحية الإصلاح — 0315.</summary>
public sealed partial class ServiceTransferPaidBalanceTests
{
    private async Task<ShiftEditableLine> EditableTransferLineAsync(Fixture f, Guid transferId)
    {
        var actor = await _db.AdminActorAsync();
        return Assert.Single(await _db.ShiftEdit().ListAsync(actor, f.ShiftId),
            r => r.EntityType == "service_transfer" && r.DocId == transferId);
    }

    [Fact]
    public async Task Draft_edit_and_delete_recalculate_quantity_and_paid_balance()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("EDIT", deposit: 500);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        var row = await EditableTransferLineAsync(f, draft.Id);

        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "service_transfer", DocId = draft.Id,
            LineId = row.LineId, Field = "quantity", NewValue = "3"
        });
        Assert.Equal((500m, 200m, 0m), await BalanceAsync(f.BookingId));
        Assert.Equal((300m, 300m, 0m), await BalanceAsync(draft.TargetBookingId!.Value));
        Assert.Equal(2m, await ScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id",
            new { id = f.BookingLineId }));

        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "service_transfer", DocId = draft.Id,
            LineId = row.LineId, Field = "quantity", NewValue = "1"
        });
        Assert.Equal((500m, 400m, 0m), await BalanceAsync(f.BookingId));
        Assert.Equal((100m, 100m, 0m), await BalanceAsync(draft.TargetBookingId!.Value));

        var deleted = await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = f.ShiftId, EntityType = "service_transfer", DocId = draft.Id,
            LineId = row.LineId
        });
        Assert.True(deleted.Deleted);
        Assert.Equal(5m, await ScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id",
            new { id = f.BookingLineId }));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT transferred_qty FROM booking_lines WHERE id = @id",
            new { id = f.BookingLineId }));
        Assert.Equal((500m, 500m, 0m), await BalanceAsync(f.BookingId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM service_transfer_paid_allocations " +
            "WHERE target_booking_id = @id", new { id = draft.TargetBookingId.Value }));
    }

    [Fact]
    public async Task Draft_edit_delete_and_posted_reverse_are_blocked_after_recipient_use()
    {
        var actor = await _db.AdminActorAsync();
        var executed = await SetupAsync("LOCKEX", deposit: 500);
        var draft = await TransferAsync(executed, executed.From.Id, executed.To.Id,
            executed.BookingLineId, 2);
        var targetLine = await TargetLineAsync(draft);
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = targetLine, Quantity = 1 });
        var row = await EditableTransferLineAsync(executed, draft.Id);
        var editError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = executed.ShiftId, EntityType = "service_transfer", DocId = draft.Id,
                LineId = row.LineId, Field = "quantity", NewValue = "3"
            }));
        Assert.Equal("validation.transfer_edit_locked", editError.Code);
        var deleteError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
            {
                ShiftId = executed.ShiftId, EntityType = "service_transfer", DocId = draft.Id,
                LineId = row.LineId
            }));
        Assert.Equal("validation.transfer_edit_locked", deleteError.Code);
        await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
        var reverseError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ServiceTransferRepo.ReverseAsync(draft.Id, "اختبار", actor.UserId));
        Assert.Equal("validation.transfer_edit_locked", reverseError.Code);

        var onward = await SetupAsync("LOCKON", deposit: 500);
        var first = await TransferAsync(onward, onward.From.Id, onward.To.Id,
            onward.BookingLineId, 2);
        await TransferAsync(onward, onward.To.Id, onward.Third.Id,
            await TargetLineAsync(first), 1);
        var onwardRow = await EditableTransferLineAsync(onward, first.Id);
        deleteError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
            {
                ShiftId = onward.ShiftId, EntityType = "service_transfer", DocId = first.Id,
                LineId = onwardRow.LineId
            }));
        Assert.Equal("validation.transfer_edit_locked", deleteError.Code);
    }

    [Fact]
    public async Task Posted_unused_transfer_reverses_with_journal_and_restores_source()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REV", deposit: 500);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
        await CloseAndReviewAsync(f);

        var listed = Assert.Single(
            await _db.ServiceTransfers().ListPostedForReversalAsync(actor, f.Branch),
            r => r.TransferId == draft.Id);
        Assert.True(listed.IsEligible);
        Assert.Equal(200m, listed.TransferValue);

        var reversed = await _db.ServiceTransfers().ReverseAsync(actor, draft.Id, "إلغاء باتفاق");
        Assert.Equal(ServiceTransferStatuses.Reversed, reversed.Status);
        Assert.Equal(5m, await ScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id",
            new { id = f.BookingLineId }));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT transferred_qty FROM booking_lines WHERE id = @id",
            new { id = f.BookingLineId }));
        Assert.Equal((500m, 500m, 0m), await BalanceAsync(f.BookingId));
        Assert.Equal("cancelled", await ScalarAsync<string>(
            "SELECT status FROM bookings WHERE id = @id",
            new { id = draft.TargetBookingId!.Value }));
        Assert.Equal("reversed", await ScalarAsync<string>(
            "SELECT status FROM service_transfer_paid_allocations a " +
            "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
            "WHERE l.transfer_id = @id", new { id = draft.Id }));
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries " +
            "WHERE source_type IN ('service_transfer', 'service_transfer_reversal') " +
            "AND source_id = @id AND status = 'posted'", new { id = draft.Id }));
        var partyFrom = await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
            "WHERE party_type = 'C' AND party_id = @id", new { id = f.From.Id });
        var partyTo = await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
            "WHERE party_type = 'C' AND party_id = @id", new { id = f.To.Id });
        Assert.Equal(0m, partyFrom);
        Assert.Equal(0m, partyTo);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ServiceTransferRepo.ReverseAsync(draft.Id, "تكرار", actor.UserId));
    }

    [Fact]
    public async Task Repair_permission_is_registered_and_required()
    {
        Assert.True(AppRegistry.IsRegistered(ScreenCodes.SalesSettlements,
            ActionCodes.RepairServiceTransfers));
        var f = await SetupAsync("PERM", deposit: 500);
        var userId = await _db.CreateUserAsync("tp-perm", "Test-User!2026",
            new[] { f.Branch });
        var actor = new ActorContext
        {
            UserId = userId, Username = "tp-perm", IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = f.Branch, AllowedBranchIds = new[] { f.Branch },
            AllBranchIds = new[] { f.Branch }
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch,
                new[] { Guid.CreateVersion7() }));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.ServiceTransfers().ReverseAsync(actor, Guid.CreateVersion7(), null));
    }
}
