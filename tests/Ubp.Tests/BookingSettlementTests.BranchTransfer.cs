using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// «تحويل لفرع آخر» في تسوية العميلة — 0379: تُقفل الكمية في المصدر
/// ويُنشأ حجز بنفس الخدمة والكمية والسعر للعميلة الجديدة في الهدف،
/// وينتقل المستحق والدفعة المقدمة على الجاري بين الفرعين بقيدين
/// مرحّلين وسطر سالب في شفت المصدر وموجب في شفت الهدف بلا خزينة.
/// </summary>
public sealed partial class BookingSettlementTests
{
    [Fact]
    public async Task Branch_transfer_moves_booking_due_and_advance_on_current_accounts()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var f = await SetupAsync("BTR", pay: 200);
        var targetBranch = await _db.CreateBranchAsync("BS-TB-BTR", "فرع الهدف BTR");
        await _db.CreateWarehouseAsync("BS-TW-BTR", "مخزن الهدف BTR", targetBranch);
        var targetCustomer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput
            {
                Code = "BS-TC-BTR", NameAr = "عميلة الهدف BTR",
                Phone = "01000000001", ScopeType = "BRANCH",
                BranchId = targetBranch, BranchIds = new List<Guid> { targetBranch }
            });

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
            UPDATE branches SET current_account_id = @account WHERE id = @id
            """, new { account = chart["1130"].Id, id = f.Branch });
        await connection.ExecuteAsync("""
            UPDATE branches SET current_account_id = @account WHERE id = @id
            """, new { account = chart["1140"].Id, id = targetBranch });
        // دفعة مقدمة غير مخصصة قائمة في فرع المصدر تنتقل مع التحويل.
        await connection.ExecuteAsync("""
            INSERT INTO customer_unallocated_advance_movements
                (id, branch_id, customer_id, movement_type, source_kind, amount,
                 status, created_by)
            VALUES (@id, @branchId, @customerId, 'deposit', 'standalone', 70,
                    'active', @userId)
            """, new { id = Guid.CreateVersion7(), branchId = f.Branch,
                customerId = f.Customer.Id, userId = actor.UserId });

        var sourceShift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        BookingSettlementInput Input() => new()
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id,
            SettlementType = BookingSettlementTypes.BranchTransfer,
            TargetBranchId = targetBranch, TargetCustomerId = targetCustomer.Id,
            TransferUnallocatedAdvanceAmount = 70,
            DocDate = DateTime.Today,
            Lines =
            {
                new BookingSettlementLineInput
                {
                    BookingId = f.Booking.Id, BookingLineId = f.LineId,
                    ExternalUnitPrice = 50
                }
            }
        };

        // بلا شفت مفتوح في الهدف تُرفض العملية كلها ولا يتقفل المتبقي.
        var refused = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingSettlements().SettleAsync(actor, Input()));
        Assert.Equal("validation.branch_open_shift_required", refused.Code);
        Assert.Equal(3, await connection.ExecuteScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id",
            new { id = f.LineId }));

        var targetShift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = targetBranch });
        var result = await _db.BookingSettlements().SettleAsync(actor, Input());

        Assert.Equal(100, result.TotalRefund);
        Assert.Equal(3, result.TotalSettledQty);
        Assert.Equal(Guid.Empty, result.VoucherId);
        Assert.NotNull(result.NewBookingId);

        var target = await connection.QuerySingleAsync<(Guid Branch, Guid Customer,
            decimal Total, decimal Deposit, decimal Due, decimal Qty)>("""
            SELECT b.branch_id, b.customer_id, b.total_amount, b.deposit_amount,
                   (SELECT remaining_amount FROM v_customer_booking_balances
                    WHERE booking_id = b.id),
                   (SELECT SUM(reserved_qty) FROM booking_lines
                    WHERE booking_id = b.id)
            FROM bookings b WHERE b.id = @id
            """, new { id = result.NewBookingId });
        Assert.Equal(targetBranch, target.Branch);
        Assert.Equal(targetCustomer.Id, target.Customer);
        Assert.Equal(300, target.Total);
        Assert.Equal(100, target.Deposit);
        Assert.Equal(200, target.Due);
        Assert.Equal(3, target.Qty);
        Assert.Equal(0, await connection.ExecuteScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id = @id",
            new { id = f.Booking.Id }));

        var settlement = await connection.QuerySingleAsync<(string Type, string Status,
            Guid? TargetBranch, Guid? TargetCustomer, decimal Advance,
            Guid? SourceEntry, Guid? TargetEntry)>("""
            SELECT settlement_type, status, target_branch_id, target_customer_id,
                   transfer_advance_amount, journal_entry_id,
                   target_journal_entry_id
            FROM customer_account_settlements WHERE id = @id
            """, new { id = result.SettlementId });
        Assert.Equal(BookingSettlementTypes.BranchTransfer, settlement.Type);
        Assert.Equal("posted", settlement.Status);
        Assert.Equal(targetBranch, settlement.TargetBranch);
        Assert.Equal(targetCustomer.Id, settlement.TargetCustomer);
        Assert.Equal(70, settlement.Advance);
        Assert.NotNull(settlement.SourceEntry);
        Assert.NotNull(settlement.TargetEntry);

        // قيدا الجاري مرحّلان: المصدر مدين جاري الهدف 170 (100 مستحق
        // التسوية + 70 دفعة مقدمة) وفرق إعادة التسعير 100، والهدف عكسه.
        var legs = (await connection.QueryAsync<(Guid Entry, Guid Account,
            decimal Debit, decimal Credit, Guid? Customer)>("""
            SELECT entry_id, account_id, debit, credit, customer_id
            FROM journal_entry_lines
            WHERE entry_id IN (@source, @target)
            """, new { source = settlement.SourceEntry,
                target = settlement.TargetEntry })).ToList();
        Assert.Contains(legs, l => l.Entry == settlement.SourceEntry &&
            l.Account == chart["1140"].Id && l.Debit == 170 && l.Credit == 0);
        Assert.Contains(legs, l => l.Entry == settlement.TargetEntry &&
            l.Account == chart["1130"].Id && l.Debit == 0 && l.Credit == 170);
        Assert.Equal(2, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM journal_entries
            WHERE id IN (@source, @target) AND status = 'posted'
            """, new { source = settlement.SourceEntry,
                target = settlement.TargetEntry }));

        var sourceSheet = await _db.BookingSettlements().GetSheetAsync(actor,
            f.Branch, f.Customer.Id);
        Assert.Equal(0, sourceSheet!.UnallocatedAdvanceAmount);
        var targetSheet = await _db.BookingSettlements().GetSheetAsync(actor,
            targetBranch, targetCustomer.Id);
        Assert.Equal(70, targetSheet!.UnallocatedAdvanceAmount);

        var sourceReport = await _db.TreasuryService()
            .GetShiftReportAsync(actor, sourceShift.Id);
        var sourceLine = Assert.Single(sourceReport.Lines,
            l => l.Source == "تحويل لفرع آخر");
        Assert.Equal(-170, sourceLine.Collected);
        var targetReport = await _db.TreasuryService()
            .GetShiftReportAsync(actor, targetShift.Id);
        var targetLine = Assert.Single(targetReport.Lines,
            l => l.Source == "تحويل لفرع آخر");
        Assert.Equal(170, targetLine.Collected);

        // كشف حساب الجاري بين الفرعين: الصادر من المصدر مدين له على
        // الهدف 170 بمستنده والعميلتين، ومن منظور الهدف دائن عليه،
        // وبفترة تبدأ بعد التحويل يصبح رصيد أول المدة 170 بلا حركات.
        var statement = await _db.AccountingReports()
            .BranchCurrentStatementAsync(actor, f.Branch, targetBranch,
                DateTime.Today, DateTime.Today);
        Assert.Equal(0, statement.OpeningBalance);
        var row = Assert.Single(statement.Rows);
        Assert.True(row.IsOutgoing);
        Assert.Equal(170, row.Debit);
        Assert.Equal(0, row.Credit);
        Assert.Equal(170, row.RunningBalance);
        Assert.False(string.IsNullOrWhiteSpace(row.DocumentNo));
        Assert.False(string.IsNullOrWhiteSpace(row.EntryNo));
        Assert.Equal(f.Customer.NameAr, row.CustomerName);
        Assert.Equal("عميلة الهدف BTR", row.CounterCustomerName);
        Assert.Equal(170, statement.TotalFor);
        Assert.Equal(0, statement.TotalAgainst);
        Assert.Equal(170, statement.ClosingBalance);

        var reverse = await _db.AccountingReports()
            .BranchCurrentStatementAsync(actor, targetBranch, f.Branch,
                DateTime.Today, DateTime.Today);
        var reverseRow = Assert.Single(reverse.Rows);
        Assert.False(reverseRow.IsOutgoing);
        Assert.Equal(0, reverseRow.Debit);
        Assert.Equal(170, reverseRow.Credit);
        Assert.Equal(-170, reverseRow.RunningBalance);
        Assert.Equal("عميلة الهدف BTR", reverseRow.CustomerName);
        Assert.Equal(0, reverse.TotalFor);
        Assert.Equal(170, reverse.TotalAgainst);
        Assert.Equal(-170, reverse.ClosingBalance);

        var nextPeriod = await _db.AccountingReports()
            .BranchCurrentStatementAsync(actor, f.Branch, targetBranch,
                DateTime.Today.AddDays(1), DateTime.Today.AddDays(1));
        Assert.Equal(170, nextPeriod.OpeningBalance);
        Assert.Empty(nextPeriod.Rows);
        Assert.Equal(170, nextPeriod.ClosingBalance);
    }
}
