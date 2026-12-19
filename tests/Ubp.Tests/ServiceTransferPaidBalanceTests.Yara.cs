using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>حالة يارا حرفياً في اختبارات الرصيد المدفوع المنقول — 0315.</summary>
public sealed partial class ServiceTransferPaidBalanceTests
{
    [Fact]
    public async Task Yara_case_is_paid_from_draft_through_shift_review_and_execution()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("YARA", quantity: 4600, unitPrice: 0.4348m,
            deposit: 2000.08m);
        var available = Assert.Single(
            await _db.ServiceTransferRepo.ListAvailableAsync(f.Branch, f.From.Id));
        Assert.Equal(2000.08m, available.AvailablePaidAmount);
        Assert.Contains("0.4348", available.Display);

        var draft = await TransferAsync(f, f.From.Id, f.To.Id, f.BookingLineId, 4600);
        var targetBookingId = draft.TargetBookingId!.Value;
        var targetLineId = await TargetLineAsync(draft);
        Assert.Equal(2000.08m, draft.TotalAmount);
        Assert.Equal((2000.08m, 0m, 0m), await BalanceAsync(f.BookingId));
        Assert.Equal((2000.08m, 2000.08m, 0m), await BalanceAsync(targetBookingId));

        var consumption = await _db.Reservations().GetConsumptionDetailAsync(actor, targetLineId);
        var transferLine = Assert.Single(consumption!.Lines);
        Assert.Equal(-4600m, consumption.TotalConsumed);
        Assert.Equal("consumption.source_transfer", transferLine.Source);
        Assert.Equal(-4600m, transferLine.Quantity);
        Assert.Equal(1, transferLine.Documents);
        Assert.Equal(DateTime.Today, transferLine.FirstDate);
        Assert.Equal("consumption.note_transfer_in_draft", transferLine.Note);

        Assert.Empty(await _db.BookingCollections().ListOutstandingAsync(actor, f.Branch, f.To.Id));
        Assert.Empty(await _db.BookingCollections().ListOutstandingAsync(actor, f.Branch, f.From.Id));
        var chargeable = await _db.BookingCharges().GetChargeableAsync(actor, f.Branch,
            targetBookingId);
        Assert.Equal(2000.08m, chargeable.PaidAmount);
        Assert.Equal(0m, chargeable.RemainingDue);
        Assert.Equal(0m, chargeable.CapAmount);
        var collectError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCollections().CollectAsync(actor, new BookingCollectionInput
            {
                BranchId = f.Branch, CustomerId = f.To.Id, TreasuryId = f.TreasuryId,
                TreasuryMethodId = f.MethodId, DocDate = DateTime.Today,
                Lines = { new BookingCollectionLineInput { BookingId = targetBookingId, Amount = 1 } }
            }));
        Assert.Equal("validation.collection_exceeds_remaining", collectError.Code);
        var chargeError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCharges().CreateAsync(actor, new BookingChargeInput
            {
                BranchId = f.Branch, BookingId = targetBookingId,
                ChargeKind = BookingChargeKinds.Employee, EmployeeId = f.EmployeeId,
                Amount = 1, DocDate = DateTime.Today
            }));
        Assert.Equal("validation.booking_charge_exceeds_due", chargeError.Code);

        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var lines = report.Lines.Where(l => l.Source == "خدمات محولة").ToList();
        Assert.Contains(lines, l => l.CustomerName == f.From.NameAr && l.Quantity == -4600m
            && l.Collected == -2000.08m && l.Revenue == 0m && l.TreasuryName is null);
        Assert.Contains(lines, l => l.CustomerName == f.To.NameAr && l.Quantity == 4600m
            && l.Collected == 2000.08m && l.Revenue == 0m && l.TreasuryName is null);
        Assert.Equal(0m, lines.Sum(l => l.Collected));
        Assert.Equal(0m, lines.Sum(l => l.Revenue));

        // تنفيذ قبل اعتماد الشفت، ثم ترحيل التحويل: القيد مسودة على الشفت.
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = targetLineId, Quantity = 1000 });
        var posted = await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
        var entryId = posted.JournalEntryId!.Value;
        Assert.Equal("draft", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = entryId }));
        Assert.Equal(f.ShiftId, await ScalarAsync<Guid?>(
            "SELECT shift_id FROM journal_entries WHERE id = @id", new { id = entryId }));
        var advancesId = await ScalarAsync<Guid>(
            "SELECT account_id FROM posting_defaults WHERE setting_key = 'customer_advances'",
            new { });
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var journal = (await connection.QueryAsync<(Guid AccountId, Guid? CustomerId,
                decimal Debit, decimal Credit)>(
                "SELECT account_id AS AccountId, customer_id AS CustomerId, debit AS Debit, " +
                "credit AS Credit FROM journal_entry_lines WHERE entry_id = @id ORDER BY line_no",
                new { id = entryId })).ToList();
            Assert.Equal(2, journal.Count);
            Assert.All(journal, l => Assert.Equal(advancesId, l.AccountId));
            Assert.Contains(journal, l => l.CustomerId == f.From.Id && l.Debit == 2000.08m);
            Assert.Contains(journal, l => l.CustomerId == f.To.Id && l.Credit == 2000.08m);
        }
        var stmtTo = await _db.AccountingReportRepo.PartyStatementAsync('C', f.To.Id,
            DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1), Array.Empty<Guid>());
        Assert.Contains(stmtTo.Rows, r => r.Credit == 2000.08m && r.Debit == 0m);
        var stmtFrom = await _db.AccountingReportRepo.PartyStatementAsync('C', f.From.Id,
            DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1), Array.Empty<Guid>());
        Assert.Contains(stmtFrom.Rows, r => r.Debit == 2000.08m && r.Credit == 0m);

        await CloseAndReviewAsync(f);
        Assert.Equal("posted", await ScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = entryId }));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE source_type = 'service_transfer' " +
            "AND source_id = @id AND status <> 'cancelled'", new { id = draft.Id }));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries WHERE source_type = 'service_transfer' " +
            "AND source_id = @id AND status = 'posted'", new { id = draft.Id }));

        // تنفيذ الباقي بعد الاعتماد: لا تحصيلات مستحقة بأي معيار.
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = targetLineId, Quantity = 3600 });
        foreach (var criterion in new[]
                 { DueCollectionCriterion.ExecutedExceedsPaid, DueCollectionCriterion.AnyRemainingDue })
        {
            var due = await _db.SalesFinance().ListDueCollectionsAsync(actor,
                new DueCollectionsFilter
                {
                    BranchId = f.Branch, CustomerId = f.To.Id, Criterion = criterion,
                    ViewMode = DueCollectionViewMode.Aggregated
                });
            Assert.DoesNotContain(due.Rows, r => r.BookingId == targetBookingId);
        }
        Assert.Equal((2000.08m, 2000.08m, 0m), await BalanceAsync(targetBookingId));
    }

}
