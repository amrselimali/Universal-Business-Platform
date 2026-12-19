using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>إصلاح تحويلات قديمة بلا تخصيص: معاينة، تطبيق، استثناءات، منع تكرار — 0315.</summary>
public sealed partial class ServiceTransferPaidBalanceTests
{
    private static async Task MakeLegacyAsync(Guid transferId)
    {
        await ExecuteSqlAsync("""
            DELETE FROM service_transfer_paid_allocations a
            USING service_transfer_lines l
            WHERE a.transfer_line_id = l.id AND l.transfer_id = @id;
            UPDATE service_transfer_lines
            SET target_booking_line_id = NULL, net_amount = 0, tax_amount = 0,
                paid_amount = 0, cash_paid_amount = 0
            WHERE transfer_id = @id
            """, new { id = transferId });
    }

    private static async Task MakeLegacyJournalAsync(Fixture f, Guid entryId)
    {
        var receivable = await ScalarAsync<Guid>(
            "SELECT account_id FROM posting_defaults WHERE setting_key = 'customer_receivable'",
            new { });
        await ExecuteSqlAsync("""
            UPDATE journal_entry_lines
            SET account_id = @receivable,
                debit = CASE WHEN customer_id = @toCustomer THEN debit + credit ELSE 0 END,
                credit = CASE WHEN customer_id = @fromCustomer THEN debit + credit ELSE 0 END
            WHERE entry_id = @entryId
            """, new
        {
            receivable, entryId, toCustomer = f.To.Id, fromCustomer = f.From.Id
        });
    }

    [Fact]
    public async Task Legacy_draft_repair_adds_allocation_once()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REPD", deposit: 500);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        await MakeLegacyAsync(draft.Id);
        Assert.Equal((200m, 0m, 200m), await BalanceAsync(draft.TargetBookingId!.Value));

        var preview = Assert.Single(
            await _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch));
        Assert.True(preview.IsEligible);
        Assert.Equal("eligible_draft", preview.ReasonCode);
        Assert.Equal(200m, preview.TransferValue);
        Assert.Equal(500m, preview.AvailablePaidAmount);

        var result = await _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch,
            new[] { draft.Id });
        Assert.Equal(1, result.RepairedTransfers);
        Assert.Equal(200m, result.RepairedAmount);
        Assert.Equal((200m, 200m, 0m), await BalanceAsync(draft.TargetBookingId.Value));
        Assert.Equal(actor.UserId, await ScalarAsync<Guid?>(
            "SELECT repaired_by FROM service_transfer_paid_allocations a " +
            "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
            "WHERE l.transfer_id = @id", new { id = draft.Id }));
        Assert.Empty(await _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch));
        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch, new[] { draft.Id }));
        Assert.Equal("validation.transfer_repair_stale", error.Code);
    }

    [Fact]
    public async Task Legacy_posted_with_draft_shift_journal_is_corrected_on_same_shift()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REPJ", deposit: 500);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        var posted = await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
        var oldEntryId = posted.JournalEntryId!.Value;
        await MakeLegacyAsync(draft.Id);
        await MakeLegacyJournalAsync(f, oldEntryId);

        var preview = Assert.Single(
            await _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch));
        Assert.True(preview.IsEligible);
        Assert.Equal("eligible_draft_journal", preview.ReasonCode);
        await _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch, new[] { draft.Id });

        Assert.Equal("cancelled", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = oldEntryId }));
        var repaired = await _db.ServiceTransferRepo.GetAsync(draft.Id);
        var newEntryId = repaired!.JournalEntryId!.Value;
        Assert.NotEqual(oldEntryId, newEntryId);
        Assert.Equal("draft", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = newEntryId }));
        Assert.Equal(f.ShiftId, await ScalarAsync<Guid?>(
            "SELECT shift_id FROM journal_entries WHERE id = @id", new { id = newEntryId }));
        Assert.Equal(oldEntryId, await ScalarAsync<Guid?>(
            "SELECT original_journal_entry_id FROM service_transfer_paid_allocations a " +
            "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
            "WHERE l.transfer_id = @id", new { id = draft.Id }));
        Assert.Equal(newEntryId, await ScalarAsync<Guid?>(
            "SELECT correction_journal_entry_id FROM service_transfer_paid_allocations a " +
            "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
            "WHERE l.transfer_id = @id", new { id = draft.Id }));

        await CloseAndReviewAsync(f);
        Assert.Equal("posted", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = newEntryId }));
        Assert.Equal(200m, await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
            "WHERE party_type = 'C' AND party_id = @id", new { id = f.From.Id }));
        Assert.Equal(-200m, await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
            "WHERE party_type = 'C' AND party_id = @id", new { id = f.To.Id }));
    }

    [Fact]
    public async Task Legacy_posted_journal_gets_linked_correction_and_old_entry_remains()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REPP", deposit: 500);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        var posted = await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
        var oldEntryId = posted.JournalEntryId!.Value;
        await MakeLegacyAsync(draft.Id);
        await MakeLegacyJournalAsync(f, oldEntryId);
        await CloseAndReviewAsync(f);
        Assert.Equal("posted", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = oldEntryId }));

        var preview = Assert.Single(
            await _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch));
        Assert.True(preview.IsEligible);
        Assert.Equal("eligible_posted_journal", preview.ReasonCode);
        await _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch, new[] { draft.Id });

        Assert.Equal("posted", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = oldEntryId }));
        var correctionId = await ScalarAsync<Guid>(
            "SELECT correction_journal_entry_id FROM service_transfer_paid_allocations a " +
            "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
            "WHERE l.transfer_id = @id", new { id = draft.Id });
        Assert.Equal("posted", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = correctionId }));
        Assert.Equal(4, await ScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entry_lines WHERE entry_id = @id",
            new { id = correctionId }));
        Assert.Equal(200m, await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
            "WHERE party_type = 'C' AND party_id = @id", new { id = f.From.Id }));
        Assert.Equal(-200m, await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(debit - credit), 0) FROM party_balances " +
            "WHERE party_type = 'C' AND party_id = @id", new { id = f.To.Id }));
        Assert.Equal((200m, 200m, 0m), await BalanceAsync(draft.TargetBookingId!.Value));
        Assert.Empty(await _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch));
    }

    [Fact]
    public async Task Legacy_exceptions_are_previewed_and_not_repaired()
    {
        var actor = await _db.AdminActorAsync();
        var paid = await SetupAsync("EXPAID", deposit: 500);
        var paidDraft = await TransferAsync(paid, paid.From.Id, paid.To.Id,
            paid.BookingLineId, 2);
        await MakeLegacyAsync(paidDraft.Id);
        await ExecuteSqlAsync(
            "UPDATE bookings SET deposit_amount = 50 WHERE id = @id",
            new { id = paidDraft.TargetBookingId!.Value });
        var preview = Assert.Single(
            await _db.ServiceTransfers().PreviewRepairAsync(actor, paid.Branch));
        Assert.False(preview.IsEligible);
        Assert.Equal("recipient_paid", preview.ReasonCode);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ServiceTransfers().ApplyRepairAsync(actor, paid.Branch, new[] { paidDraft.Id }));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM service_transfer_paid_allocations " +
            "WHERE target_booking_id = @id", new { id = paidDraft.TargetBookingId.Value }));

        var unpaid = await SetupAsync("EXUNP", deposit: 500);
        var unpaidDraft = await TransferAsync(unpaid, unpaid.From.Id, unpaid.To.Id,
            unpaid.BookingLineId, 2);
        await MakeLegacyAsync(unpaidDraft.Id);
        await ExecuteSqlAsync("UPDATE bookings SET deposit_amount = 0 WHERE id = @id",
            new { id = unpaid.BookingId });
        preview = Assert.Single(
            await _db.ServiceTransfers().PreviewRepairAsync(actor, unpaid.Branch));
        Assert.False(preview.IsEligible);
        Assert.Equal("source_unpaid", preview.ReasonCode);
    }

    [Fact]
    public async Task Legacy_sequential_repair_respects_creation_order()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REPSEQ", deposit: 300);
        var first = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 1);
        var second = await TransferAsync(f, f.From.Id, f.Third.Id, f.BookingLineId, 1);
        await MakeLegacyAsync(first.Id);
        await MakeLegacyAsync(second.Id);

        var preview = await _db.ServiceTransfers().PreviewRepairAsync(actor, f.Branch);
        Assert.Equal(2, preview.Count);
        Assert.Equal(first.Id, preview[0].TransferId);
        Assert.Equal(300m, preview[0].AvailablePaidAmount);
        Assert.Equal(second.Id, preview[1].TransferId);
        Assert.Equal(200m, preview[1].AvailablePaidAmount);
        Assert.All(preview, r => Assert.True(r.IsEligible));

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch, new[] { second.Id }));
        Assert.Equal("validation.transfer_repair_stale", error.Code);
        var result = await _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch,
            new[] { first.Id, second.Id });
        Assert.Equal(2, result.RepairedTransfers);
        Assert.Equal((100m, 100m, 0m), await BalanceAsync(first.TargetBookingId!.Value));
        Assert.Equal((100m, 100m, 0m), await BalanceAsync(second.TargetBookingId!.Value));
        Assert.Equal((500m, 100m, 200m), await BalanceAsync(f.BookingId));
    }
}
