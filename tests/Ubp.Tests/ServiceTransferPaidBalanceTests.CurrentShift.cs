using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>أثر إصلاح تحويل قديم على الشفت الأصلي المعتمد والشفت الحالي — 0315.</summary>
public sealed partial class ServiceTransferPaidBalanceTests
{
    [Fact]
    public async Task Legacy_repair_after_original_shift_approval_shows_only_correction_now()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REPCUR", deposit: 500);
        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 2);
        var posted = await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
        var oldEntryId = posted.JournalEntryId!.Value;
        await MakeLegacyAsync(draft.Id);
        await MakeLegacyJournalAsync(f, oldEntryId);
        await CloseAndReviewAsync(f);

        var oldBefore = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var oldTransferLines = oldBefore.Lines.Where(l => l.Source == "خدمات محولة").ToList();
        Assert.Equal(2, oldTransferLines.Count);
        Assert.All(oldTransferLines, l => Assert.Equal(0m, l.Collected));
        Assert.All(oldTransferLines, l => Assert.Equal(0m, l.Revenue));

        var currentShift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var currentBefore = await _db.TreasuryService()
            .GetShiftReportAsync(actor, currentShift.Id);
        var expectedBefore = currentBefore.CashCounts.Sum(c => c.ExpectedCash);

        await _db.ServiceTransfers().ApplyRepairAsync(actor, f.Branch, new[] { draft.Id });
        var correctionId = await ScalarAsync<Guid>(
            "SELECT correction_journal_entry_id FROM service_transfer_paid_allocations a " +
            "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
            "WHERE l.transfer_id = @id", new { id = draft.Id });
        Assert.Equal("draft", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = correctionId }));
        Assert.Equal(currentShift.Id, await ScalarAsync<Guid?>(
            "SELECT shift_id FROM journal_entries WHERE id = @id", new { id = correctionId }));
        Assert.Equal(DateTime.Today, await ScalarAsync<DateTime>(
            "SELECT entry_date FROM journal_entries WHERE id = @id", new { id = correctionId }));
        Assert.Equal("posted", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = oldEntryId }));

        var current = await _db.TreasuryService().GetShiftReportAsync(actor, currentShift.Id);
        var correction = Assert.Single(current.Lines,
            l => l.Source == "تصحيح تحويل خدمات قديم");
        Assert.Contains(f.From.NameAr, correction.CustomerName);
        Assert.Contains(f.To.NameAr, correction.CustomerName);
        Assert.Contains(draft.DocNo!, correction.ItemName);
        Assert.Contains("200.00", correction.ItemName);
        Assert.Contains("بلا حركة خزينة", correction.ItemName);
        Assert.Equal(0m, correction.Collected);
        Assert.Equal(0m, correction.Revenue);
        Assert.Equal(0m, correction.Quantity);
        Assert.Null(correction.TreasuryName);
        Assert.DoesNotContain(current.Lines, l => l.Source == "خدمات محولة");
        Assert.Equal(currentBefore.CollectionsTotal, current.CollectionsTotal);
        Assert.Equal(currentBefore.RevenuesTotal, current.RevenuesTotal);
        Assert.Equal(expectedBefore, current.CashCounts.Sum(c => c.ExpectedCash));

        var oldAfter = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var oldAfterLines = oldAfter.Lines.Where(l => l.Source == "خدمات محولة").ToList();
        Assert.Equal(oldTransferLines.Sum(l => l.Collected),
            oldAfterLines.Sum(l => l.Collected));
        Assert.Equal(oldTransferLines.Sum(l => l.Revenue),
            oldAfterLines.Sum(l => l.Revenue));
        Assert.Equal(oldTransferLines.Sum(l => l.Quantity),
            oldAfterLines.Sum(l => l.Quantity));
        Assert.DoesNotContain(oldAfter.Lines, l => l.Source == "تصحيح تحويل خدمات قديم");
        Assert.Equal((200m, 200m, 0m), await BalanceAsync(draft.TargetBookingId!.Value));
    }
}
