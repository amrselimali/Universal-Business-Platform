using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من ShiftEditDeleteTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ShiftEditDeleteTests
{
    [Fact]
    public async Task Posted_document_line_cannot_be_deleted()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupBookingAsync("8");
        var chart = await _db.SeedAccountingAsync();
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "SD-SP-8", NameAr = "مورد حذف 8" });
        var expenseId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync("""
                INSERT INTO operating_expenses (id, branch_id, doc_date, supplier_id, status,
                    total_amount)
                VALUES (@id, @branch, current_date, @supplier, 'POSTED', 100)
                """, new { id = expenseId, branch = f.Branch, supplier = supplier.Id });
            await connection.ExecuteAsync("""
                INSERT INTO operating_expense_lines
                    (id, expense_id, line_no, account_id, description, quantity, unit_price, amount)
                VALUES (@line, @expense, 1, @account, 'بند مُرحّل', 1, 100, 100)
                """, new { line = lineId, expense = expenseId, account = chart["5490"].Id });
        }

        var error = await Assert.ThrowsAsync<ValidationAppException>(() => _db.ShiftEdit()
            .DeleteAsync(actor, DeleteInput(f, "operating_expense", expenseId, lineId)));
        Assert.Equal("validation.shift_delete_not_draft", error.Code);
    }

    [Fact]
    public async Task Draft_transfer_line_delete_restores_the_source_and_removes_the_target()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupBookingAsync("9", lines: 1);
        var to = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "SD-C2-9", NameAr = "عميل هدف 9" });
        // تثبيت الحجز حتى تصبح الكمية المتبقية قابلة للتحويل.
        await _db.BookingRepo.ConfirmAsync(f.BookingId, actor.UserId, reserveStock: false);
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE bookings SET deposit_amount = 200 WHERE id = @id",
                new { id = f.BookingId });
        }
        var draft = await _db.ServiceTransferRepo.CreateAsync(new ServiceTransferInput
        {
            BranchId = f.Branch, FromCustomerId = f.Customer.Id, ToCustomerId = to.Id,
            DocDate = DateTime.Today,
            Lines =
            {
                new ServiceTransferLineInput { FromBookingLineId = f.FirstLineId, Quantity = 1 }
            }
        }, actor.UserId);
        Assert.Equal(1m, await ScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id", new { id = f.FirstLineId }));

        var row = Assert.Single(await _db.ShiftEdit().ListAsync(actor, f.ShiftId),
            r => r.EntityType == "service_transfer");
        Assert.True(row.CanDelete);

        var result = await _db.ShiftEdit().DeleteAsync(actor,
            DeleteInput(f, "service_transfer", draft.Id, row.LineId));

        Assert.True(result.Deleted);
        Assert.True(result.DocumentDeleted);
        // كمية المصدر رجعت، والتحويل أُلغي، وحجز المحوَّل إليه اختفى من الشاشات.
        Assert.Equal(2m, await ScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id", new { id = f.FirstLineId }));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT transferred_qty FROM booking_lines WHERE id = @id", new { id = f.FirstLineId }));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM service_transfers WHERE id = @id", new { id = draft.Id }));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM bookings WHERE id = @id",
            new { id = draft.TargetBookingId!.Value }));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM service_transfer_paid_allocations " +
            "WHERE target_booking_id = @id", new { id = draft.TargetBookingId.Value }));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id = @id",
            new { id = f.BookingId }));
    }

    private static async Task<IReadOnlyList<Guid>> VoucherLineIdsAsync(Guid voucherId)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return (await connection.QueryAsync<Guid>(
            "SELECT id FROM voucher_lines WHERE voucher_id = @id ORDER BY line_no",
            new { id = voucherId })).ToList();
    }
}
