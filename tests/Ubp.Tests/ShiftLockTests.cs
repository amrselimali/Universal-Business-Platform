using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// بنود قفل الشفت: ١) العدّ يتقفل مرة واحدة بعد اعتماد المراجعة،
/// ٢) السند/المصروف يتسجل في يومه فلا تاريخ قديم داخل شفت مقفول،
/// ٣) قبل اعتماد المراجعة يُعاد حساب الفرق من الحركة الحالية ولو مش صفر
///    يتعمل قيد عجز/زيادة فورًا في نفس الاعتماد.
/// </summary>
public sealed class ShiftLockTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftLockTests(TestDb db) => _db = db;

    [Fact]
    public async Task Review_refreshes_variance_posts_shortage_once_and_locks_count()
    {
        var actor = await _db.AdminActorAsync();
        var f = await TreasuryFixtures.CreateAsync(_db, "SL1");
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenalties,
            f.Chart["1140"].Id);
        var service = _db.TreasuryService();
        var shift = await service.OpenShiftAsync(actor,
            new ShiftInput { BranchId = f.Branch, NormalShift = true });

        var draft = await service.CreateVoucherAsync(actor,
            TreasuryFixtures.Receipt(f, new VoucherLineInput
                { TreasuryMethodId = f.CashMethod, Amount = 100 }));
        await service.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
                { new() { TreasuryId = f.TreasuryId, CountedCash = 90 } });

        // تعديل مسودة أثناء انتظار المراجعة: الحركة بقت 120 فالفرق الحقيقي ‎-30 لا ‎-10.
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "UPDATE vouchers SET total_amount = 120 WHERE id = @id", new { id = draft.Id });
            await c.ExecuteAsync(
                "UPDATE voucher_lines SET amount = 120 WHERE voucher_id = @id",
                new { id = draft.Id });
        }

        var reviewed = await service.ReviewShiftAsync(actor, shift.Id);
        Assert.Equal(ShiftReviewStatuses.Reviewed, reviewed.ReviewStatus);
        var count = Assert.Single(await service.ListCashCountsAsync(actor, shift.Id),
            c => c.TreasuryId == f.TreasuryId);
        Assert.Equal(120m, count.ExpectedCash);
        Assert.Equal(90m, count.CountedCash);
        Assert.Equal(-30m, count.Variance);
        Assert.Equal("posted", count.Status);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var shortage = await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit), 0) FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            JOIN shift_cash_counts c ON c.journal_entry_id = e.id
            WHERE c.shift_id = @shiftId AND e.source_type = 'cash_shift' AND e.status = 'posted'
            """, new { shiftId = shift.Id });
        Assert.Equal(30m, shortage);

        // العدّ اتقفل مرة واحدة: إعادة الاعتماد مرفوضة ولا قيد فرق ثانٍ.
        var again = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.ReviewShiftAsync(actor, shift.Id));
        Assert.Equal("validation.shift_review_locked", again.Code);

        // التقرير بعد الاعتماد يعرض العدّ المعتمد كما هو ولا يعيد حسابه.
        var report = await service.GetShiftReportAsync(actor, shift.Id);
        var shown = Assert.Single(report.CashCounts, c => c.TreasuryId == f.TreasuryId);
        Assert.Equal(120m, shown.ExpectedCash);
        Assert.Equal(-30m, shown.Variance);
    }

    [Fact]
    public async Task Backdated_voucher_or_expense_inside_closed_shift_is_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var f = await TreasuryFixtures.CreateAsync(_db, "SL2");
        var service = _db.TreasuryService();
        var shift = await service.OpenShiftAsync(actor,
            new ShiftInput { BranchId = f.Branch, NormalShift = true });
        await service.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
                { new() { TreasuryId = f.TreasuryId, CountedCash = 0 } });

        // الشفت المقفول كان أمس: أي مستند بتاريخ أمس الآن داخل شفت مقفول.
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                UPDATE cashier_shifts
                SET opened_at = opened_at - interval '1 day',
                    closed_at = closed_at - interval '1 day'
                WHERE id = @id
                """, new { id = shift.Id });
        }
        var yesterday = DateTime.Today.AddDays(-1);

        var voucher = TreasuryFixtures.Receipt(f, new VoucherLineInput
            { TreasuryMethodId = f.CashMethod, Amount = 50 });
        voucher.DocDate = yesterday;
        var voucherError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.CreateVoucherAsync(actor, voucher));
        Assert.Equal("validation.shift_doc_date_locked", voucherError.Code);

        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "SL2-S", NameAr = "مورد قفل الشفت" });
        OperatingExpenseInput Expense(DateTime date) => new()
        {
            BranchId = f.Branch, DocDate = date, SupplierId = supplier.Id,
            Lines =
            {
                new OperatingExpenseLineInput
                {
                    AccountId = f.Chart["5300"].Id, Description = "مصروف قفل",
                    Quantity = 1, UnitPrice = 10
                }
            }
        };
        var expenseError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, Expense(yesterday)));
        Assert.Equal("validation.shift_doc_date_locked", expenseError.Code);

        // تغيير تاريخ مصروف قائم إلى أمس مرفوض كذلك.
        var created = await _db.OperatingExpenses().CreateAsync(actor, Expense(DateTime.Today));
        var updateError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().UpdateAsync(actor, created.Id, Expense(yesterday)));
        Assert.Equal("validation.shift_doc_date_locked", updateError.Code);

        // مستند اليوم يتسجل في يومه، وتاريخ قديم خارج أي شفت مقفول لا يمنعه القفل.
        var today = await service.CreateVoucherAsync(actor,
            TreasuryFixtures.Receipt(f, new VoucherLineInput
                { TreasuryMethodId = f.CashMethod, Amount = 50 }));
        Assert.NotEqual(Guid.Empty, today.Id);
        var old = TreasuryFixtures.Receipt(f, new VoucherLineInput
            { TreasuryMethodId = f.CashMethod, Amount = 50 });
        old.DocDate = DateTime.Today.AddDays(-10);
        var oldCreated = await service.CreateVoucherAsync(actor, old);
        Assert.NotEqual(Guid.Empty, oldCreated.Id);
    }
}
