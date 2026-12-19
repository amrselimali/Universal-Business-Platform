using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

public sealed partial class BookingSettlementTests
{
    [Fact]
    public async Task New_booking_settlement_creates_a_confirmed_booking_without_a_refund_voucher()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("NEWBK", pay: 200);

        var result = await _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            SettlementType = BookingSettlementTypes.NewBooking,
            NewBookingLines =
            {
                new NewBookingLineInput { ItemId = f.ServiceId, Quantity = 1, UnitPrice = 50,
                    Notes = "عرض أول" },
                new NewBookingLineInput { ItemId = f.ServiceId, Quantity = 1, UnitPrice = 50,
                    Notes = "عرض ثان" }
            },
            NewBookingNotes = "عرض جديد",
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId, ExternalUnitPrice = 50
                }
            }
        });

        Assert.NotEqual(Guid.Empty, result.NewBookingId);
        Assert.Equal(Guid.Empty, result.VoucherId);
        Assert.Equal(100, result.TotalRefund);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var booking = await connection.QuerySingleAsync<(string Status, decimal Total,
            decimal Deposit, string? Notes)>(
            "SELECT status, total_amount, deposit_amount, notes FROM bookings WHERE id=@id",
            new { id = result.NewBookingId });
        Assert.Equal("confirmed", booking.Status);
        Assert.Equal(100, booking.Total);
        Assert.Equal(100, booking.Deposit);
        Assert.Equal("عرض جديد", booking.Notes);
        var lines = (await connection.QueryAsync<(decimal Qty, decimal Reserved)>(
            "SELECT quantity, reserved_qty FROM booking_lines WHERE booking_id=@id",
            new { id = result.NewBookingId })).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l =>
        {
            Assert.Equal(1, l.Qty);
            Assert.Equal(1, l.Reserved);
        });
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM customer_account_settlements WHERE voucher_id IS NOT NULL AND id=@id",
            new { id = result.SettlementId }));

        var settlement = await connection.QuerySingleAsync<(string Type, Guid? Journal)>(
            "SELECT settlement_type, journal_entry_id FROM customer_account_settlements WHERE id=@id",
            new { id = result.SettlementId });
        Assert.Equal("new_booking", settlement.Type);
        if (settlement.Journal.HasValue)
        {
            var entry = await _db.JournalEntryRepo.GetAsync(settlement.Journal.Value);
            Assert.Equal(EntryStatuses.Draft, entry!.Status);
        }
    }

    [Fact]
    public async Task Partial_new_booking_leaves_a_treasury_settlement_line_and_draft_receipt()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("CASH", pay: 200);

        var result = await _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
            SettlementType = BookingSettlementTypes.NewBooking,
            NewBookingLines =
            {
                new NewBookingLineInput { ItemId = f.ServiceId, Quantity = 1, UnitPrice = 50 }
            },
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId, ExternalUnitPrice = 50
                }
            }
        });

        // المستحق 100 والعروض 50 => سطر خزينة 50 استرداد للعميل.
        Assert.NotEqual(Guid.Empty, result.VoucherId);
        var voucher = await _db.TreasuryRepo.GetVoucherAsync(result.VoucherId);
        Assert.Equal(VoucherStatuses.Draft, voucher!.Status);
        Assert.Equal(50, voucher.TotalAmount);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var cash = await connection.QuerySingleAsync<(decimal Amount, string Direction)>(
            "SELECT amount, direction FROM customer_account_settlement_cash_lines WHERE settlement_id=@id",
            new { id = result.SettlementId });
        Assert.Equal(50, cash.Amount);
        Assert.Equal("refund", cash.Direction);

        var entry = await _db.JournalEntryRepo.GetBySourceAsync(EntrySources.Voucher,
            result.VoucherId);
        Assert.Equal(EntryStatuses.Draft, entry!.Status);
    }

    [Fact]
    public async Task Receipts_covering_the_service_value_leave_no_due_after_a_prior_settlement()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("PAID", pay: 500);

        // تسوية سابقة استهلكت نصيبًا من المسدد — يجب ألا تُخفّض مسدد بقية الخدمات.
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync("""
                INSERT INTO customer_account_settlements
                    (id, branch_id, customer_id, treasury_id, doc_date, status, total_refund,
                     total_settled_qty)
                VALUES (gen_random_uuid(), @branch, @customer, @treasury, current_date, 'draft',
                        111.11, 0)
                """, new { branch = f.Branch, customer = f.Customer.Id,
                    treasury = f.TreasuryId });
            await connection.ExecuteAsync("""
                INSERT INTO customer_account_settlement_lines
                    (settlement_id, line_no, booking_id, booking_line_id, item_id, booking_date,
                     booked_qty, consumed_qty, settled_qty, booked_unit_price,
                     external_unit_price, paid_amount, refund_amount)
                SELECT s.id, 1, @booking, @line, @item, current_date, 5, 0, 0, 100, 100, 111.11, 111.11
                FROM customer_account_settlements s
                WHERE s.branch_id = @branch AND s.customer_id = @customer
                """, new { booking = f.Booking.Id, line = f.LineId, item = f.ServiceId,
                    branch = f.Branch, customer = f.Customer.Id });
        }

        var detail = await _db.Reservations().GetPaymentDetailAsync(actor, f.LineId);
        Assert.NotNull(detail);
        Assert.Equal(500, detail!.PaidAmount);
        Assert.Equal(0, detail.DueAmount);
    }

    [Fact]
    public async Task Deferring_the_difference_settles_without_collecting_it()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("DEFER", pay: 200);

        // المستحق 100 والخدمة الجديدة 150 مع تأجيل الفرق وبدون خزينة.
        var result = await _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            SettlementType = BookingSettlementTypes.NewBooking, DeferDifference = true,
            NewBookingLines =
            {
                new NewBookingLineInput { ItemId = f.ServiceId, Quantity = 1, UnitPrice = 150 }
            },
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId, ExternalUnitPrice = 50
                }
            }
        });

        Assert.Equal(Guid.Empty, result.VoucherId);
        Assert.NotEqual(Guid.Empty, result.NewBookingId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var booking = await connection.QuerySingleAsync<(decimal Total, decimal Deposit)>(
            "SELECT total_amount, deposit_amount FROM bookings WHERE id=@id",
            new { id = result.NewBookingId });
        Assert.Equal(150, booking.Total);
        Assert.Equal(100, booking.Deposit);
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM customer_account_settlement_cash_lines WHERE settlement_id=@id",
            new { id = result.SettlementId }));
        var settlement = await connection.QuerySingleAsync<(Guid? Voucher, Guid? Treasury,
            string? Notes, Guid? Journal)>(
            "SELECT voucher_id, treasury_id, notes, journal_entry_id FROM customer_account_settlements WHERE id=@id",
            new { id = result.SettlementId });
        Assert.Null(settlement.Voucher);
        Assert.Null(settlement.Treasury);
        Assert.Contains("تأجيل الفرق", settlement.Notes);
        if (settlement.Journal.HasValue)
        {
            // لا سطر خزينة في القيد: حساب الخزينة غير موجود بين سطوره.
            var treasuryAccount = await connection.ExecuteScalarAsync<Guid>(
                "SELECT account_id FROM treasuries WHERE id=@id", new { id = f.TreasuryId });
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM journal_entry_lines WHERE entry_id=@entry AND account_id=@account",
                new { entry = settlement.Journal.Value, account = treasuryAccount }));
        }
        // الفرق 50 باقٍ مستحقًا على الحجز الجديد.
        var remaining = await connection.ExecuteScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id=@id",
            new { id = result.NewBookingId });
        Assert.Equal(50, remaining);
    }

    [Fact]
    public async Task Without_deferring_the_difference_is_collected_from_the_treasury()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("NODEFER", pay: 200);

        var result = await _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
            SettlementType = BookingSettlementTypes.NewBooking,
            NewBookingLines =
            {
                new NewBookingLineInput { ItemId = f.ServiceId, Quantity = 1, UnitPrice = 150 }
            },
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId, ExternalUnitPrice = 50
                }
            }
        });

        Assert.NotEqual(Guid.Empty, result.VoucherId);
        var voucher = await _db.TreasuryRepo.GetVoucherAsync(result.VoucherId);
        Assert.Equal(50, voucher!.TotalAmount);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var cash = await connection.QuerySingleAsync<(decimal Amount, string Direction)>(
            "SELECT amount, direction FROM customer_account_settlement_cash_lines WHERE settlement_id=@id",
            new { id = result.SettlementId });
        Assert.Equal(50, cash.Amount);
        Assert.Equal("collect", cash.Direction);
    }

    [Fact]
    public async Task Deferring_is_rejected_outside_a_due_difference()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("DEFERX", pay: 200);

        // تأجيل مع استرداد نقدي مرفوض.
        var refund = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
                SettlementType = BookingSettlementTypes.Refund, DeferDifference = true,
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
        Assert.Equal("validation.defer_difference_not_applicable", refund.Code);

        // تأجيل بدون فرق مستحق على العميل (الخدمة الجديدة أصغر) مرفوض.
        var smaller = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingSettlements().SettleAsync(actor, new BookingSettlementInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                SettlementType = BookingSettlementTypes.NewBooking, DeferDifference = true,
                NewBookingLines =
                {
                    new NewBookingLineInput { ItemId = f.ServiceId, Quantity = 1, UnitPrice = 50 }
                },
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
        Assert.Equal("validation.defer_difference_not_applicable", smaller.Code);
    }
}
