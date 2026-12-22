using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تجديد لقطة تقرير الشفت بعد كل تعديل أثناء المراجعة: حذف تحويل
/// مريم ‎-511‎ بلصة وتعديل إيصال ومصروف في شفت مغلق مراجعته معلقة
/// ينشئ كلٌّ منها جيل review_edit موثقاً داخل معاملة التعديل، فيطابق
/// التقرير المعروض المستندات الحية ويبقى جيل الإغلاق محفوظاً.
/// </summary>
public sealed class ShiftReportSnapshotReviewEditTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftReportSnapshotReviewEditTests(TestDb db) => _db = db;

    [Fact]
    public async Task Review_edits_refresh_snapshot_generation_by_generation()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("RE-B", "فرع تعديل مراجعة");
        var warehouse = await _db.CreateWarehouseAsync("RE-W", "مخزن تعديل مراجعة", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "RE-U", NameAr = "وحدة تعديل مراجعة" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "RE-SV", NameAr = "باكدج بلصات", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var maryam = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "RE-C1", NameAr = "مريم احمد عبد الله" });
        var recipient = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "RE-C2", NameAr = "مستلمة تعديل مراجعة" });
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "RE-SP", NameAr = "مورد تعديل مراجعة" });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "RE-T", NameAr = "خزينة تعديل مراجعة",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        var treasury = _db.TreasuryService();
        var shift = await treasury.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        // حجز مريم 511 بلصة × 0.40 = 204.40 مدفوعاً كاملاً، ثم تحويلها كلها.
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = maryam.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 511, UnitPrice = 0.40m
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        await SqlAsync("UPDATE bookings SET deposit_amount = 204.40 WHERE id = @id",
            new { id = booking.Id });
        var bookingLineId = await ScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id", new { id = booking.Id });
        var transfer = await _db.ServiceTransferRepo.CreateAsync(new ServiceTransferInput
        {
            BranchId = branch, FromCustomerId = maryam.Id, ToCustomerId = recipient.Id,
            DocDate = DateTime.Today,
            Lines =
            {
                new ServiceTransferLineInput
                { FromBookingLineId = bookingLineId, Quantity = 511 }
            }
        }, actor.UserId);
        var transferLineId = await ScalarAsync<Guid>(
            "SELECT id FROM service_transfer_lines WHERE transfer_id = @id",
            new { id = transfer.Id });

        // إيصال تحصيل 100 ومصروف مسودة 100 داخل الشفت.
        var voucher = await treasury.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Receipt, BranchId = branch,
            DocDate = DateTime.Today, PartyType = "C", PartyId = maryam.Id,
            PartyName = maryam.NameAr, TreasuryId = treasuryId,
            Lines = { new VoucherLineInput { TreasuryMethodId = methodId, Amount = 100 } }
        });
        var voucherLineId = await ScalarAsync<Guid>(
            "SELECT id FROM voucher_lines WHERE voucher_id = @id", new { id = voucher.Id });
        var expenseId = Guid.CreateVersion7();
        var expenseLineId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO operating_expenses (id, branch_id, doc_date, supplier_id, status,
                total_amount)
            VALUES (@id, @branch, current_date, @supplier, 'DRAFT', 100)
            """, new { id = expenseId, branch, supplier = supplier.Id });
        await SqlAsync("""
            INSERT INTO operating_expense_lines
                (id, expense_id, line_no, account_id, description, quantity, unit_price, amount)
            VALUES (@line, @expense, 1, @account, 'مصروف تعديل مراجعة', 1, 100, 100)
            """, new
        { line = expenseLineId, expense = expenseId, account = chart["5490"].Id });

        await treasury.CloseShiftAsync(actor, shift.Id);
        var closed = await treasury.GetShiftReportAsync(actor, shift.Id);
        Assert.Equal("close", closed.SnapshotSource);
        Assert.Equal(1, closed.SnapshotGeneration);
        Assert.Contains(closed.Lines, l => l.CustomerName == "مريم احمد عبد الله" &&
            l.Quantity == -511m && l.Collected == -204.40m);
        Assert.Equal(100m, closed.CollectionsTotal);
        Assert.Equal(100m, closed.ExpensesTotal);

        // حذف سطر التحويل أثناء المراجعة: جيل ثانٍ بلا سطر ‎-511‎.
        var deleted = await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = shift.Id, EntityType = "service_transfer",
            DocId = transfer.Id, LineId = transferLineId
        });
        Assert.True(deleted.Deleted);
        var afterDelete = await treasury.GetShiftReportAsync(actor, shift.Id);
        Assert.Equal("review_edit", afterDelete.SnapshotSource);
        Assert.Equal(2, afterDelete.SnapshotGeneration);
        Assert.DoesNotContain(afterDelete.Lines, l => l.Quantity == -511m);

        // تعديل مبلغ الإيصال 100 ← 150: جيل ثالث بإجمالي تحصيل محدّث.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "voucher", DocId = voucher.Id,
            LineId = voucherLineId, Field = "amount", NewValue = "150"
        });
        var afterVoucher = await treasury.GetShiftReportAsync(actor, shift.Id);
        Assert.Equal("review_edit", afterVoucher.SnapshotSource);
        Assert.Equal(3, afterVoucher.SnapshotGeneration);
        Assert.Equal(150m, afterVoucher.CollectionsTotal);

        // تعديل مبلغ المصروف 100 ← 130: جيل رابع بإجمالي مصروفات محدّث.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "operating_expense", DocId = expenseId,
            LineId = expenseLineId, Field = "amount", NewValue = "130"
        });
        var afterExpense = await treasury.GetShiftReportAsync(actor, shift.Id);
        Assert.Equal("review_edit", afterExpense.SnapshotSource);
        Assert.Equal(4, afterExpense.SnapshotGeneration);
        Assert.Equal(130m, afterExpense.ExpensesTotal);

        // كل الأجيال محفوظة، جيل الإغلاق غير حالي، والأسباب موثقة.
        Assert.Equal(4, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM shift_report_snapshots WHERE shift_id = @id",
            new { id = shift.Id }));
        Assert.Equal(1, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM shift_report_snapshots
            WHERE shift_id = @id AND generation = 1 AND source = 'close'
              AND NOT is_current
            """, new { id = shift.Id }));
        var reasons = (await QueryAsync<string>("""
            SELECT reason FROM shift_report_snapshots
            WHERE shift_id = @id AND source = 'review_edit' ORDER BY generation
            """, new { id = shift.Id })).ToList();
        Assert.Equal(3, reasons.Count);
        Assert.Contains("حذف", reasons[0]);
        Assert.Contains("تحويل خدمات", reasons[0]);
        Assert.Contains("إيصال/سند", reasons[1]);
        Assert.Contains("مصروف تشغيلي", reasons[2]);
    }

    private static async Task SqlAsync(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync(sql, args);
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return (await connection.ExecuteScalarAsync<T>(sql, args))!;
    }

    private static async Task<IEnumerable<T>> QueryAsync<T>(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.QueryAsync<T>(sql, args);
    }
}
