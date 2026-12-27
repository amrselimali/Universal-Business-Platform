using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تسوية رصيد بلصات/كميات على حساب محاسبي مختار — 0366:
/// يتقفل المتبقي ويُرحَّل قيد بقيمة التسوية مدينًا مقدمات العميلة
/// ودائنًا الحساب المختار، بلا سند خزينة وبلا استرداد نقدي.
/// </summary>
public sealed partial class BookingSettlementTests
{
    [Fact]
    public async Task Settle_to_account_closes_remaining_and_posts_entry_without_treasury()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var f = await SetupAsync("ACCT", pay: 200);
        var accountId = chart["4900"].Id;

        // بلا حساب تُرفض التسوية ولا يتقفل المتبقي.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                SettlementType = BookingSettlementTypes.Account,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 50
                    }
                }
            }));

        var result = await _db.BookingSettlements().SettleAsync(actor,
            new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                SettlementType = BookingSettlementTypes.Account,
                AccountId = accountId,
                DocDate = DateTime.Today,
                Lines =
                {
                    new BookingSettlementLineInput
                    {
                        BookingId = f.Booking.Id, BookingLineId = f.LineId,
                        ExternalUnitPrice = 50
                    }
                }
            });

        Assert.Equal(100, result.TotalRefund);
        Assert.Equal(3, result.TotalSettledQty);
        Assert.Equal(Guid.Empty, result.VoucherId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var line = await connection.QuerySingleAsync<(decimal Reserved, decimal Settled)>(
            "SELECT reserved_qty, settled_qty FROM booking_lines WHERE id=@id",
            new { id = f.LineId });
        Assert.Equal(0, line.Reserved);
        Assert.Equal(3, line.Settled);

        var settlement = await connection.QuerySingleAsync<(string Type, string Status,
            Guid? Voucher, Guid? Treasury, Guid? Account, Guid? Entry, int CashLines)>("""
            SELECT s.settlement_type, s.status, s.voucher_id, s.treasury_id,
                   s.account_id, s.journal_entry_id,
                   (SELECT count(*)::int FROM customer_account_settlement_cash_lines c
                    WHERE c.settlement_id = s.id)
            FROM customer_account_settlements s WHERE s.id = @id
            """, new { id = result.SettlementId });
        Assert.Equal(BookingSettlementTypes.Account, settlement.Type);
        Assert.Equal("posted", settlement.Status);
        Assert.Null(settlement.Voucher);
        Assert.Null(settlement.Treasury);
        Assert.Equal(accountId, settlement.Account);
        Assert.NotNull(settlement.Entry);
        Assert.Equal(0, settlement.CashLines);

        var entry = await connection.QuerySingleAsync<(string Status, decimal Debit,
            decimal Credit)>("""
            SELECT status, total_debit, total_credit FROM journal_entries WHERE id = @id
            """, new { id = settlement.Entry });
        Assert.Equal("posted", entry.Status);
        // 100 تسوية على الحساب + 100 فرق إعادة تسعير المستهلك.
        Assert.Equal(200, entry.Debit);
        Assert.Equal(200, entry.Credit);

        var legs = (await connection.QueryAsync<(Guid AccountId, decimal Debit,
            decimal Credit, Guid? CustomerId)>("""
            SELECT account_id, debit, credit, customer_id
            FROM journal_entry_lines WHERE entry_id = @id ORDER BY line_no
            """, new { id = settlement.Entry })).ToList();
        var advancesId = await connection.ExecuteScalarAsync<Guid>("""
            SELECT account_id FROM posting_defaults WHERE setting_key = 'customer_advances'
            """);
        Assert.Contains(legs, l => l.AccountId == advancesId && l.Debit == 100 &&
                                   l.Credit == 0 && l.CustomerId == f.Customer.Id);
        Assert.Contains(legs, l => l.AccountId == accountId && l.Debit == 0 &&
                                   l.Credit == 100);

        var sheet = await _db.BookingSettlements().GetSheetAsync(actor, f.Branch,
            f.Customer.Id);
        Assert.Empty(sheet!.Lines);
        Assert.Equal(0, sheet.UnallocatedAdvanceAmount);
    }
}
