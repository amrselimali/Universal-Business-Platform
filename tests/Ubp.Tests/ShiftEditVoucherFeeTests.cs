using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إعادة احتساب عمولة التحصيل عند تعديل بيانات الشفت بنفس معادلتي الإنشاء:
/// مثال 1,000 عمولة عميلة 10 ومزود 15، ثم تعديل المبلغ، وحفظ بلا تغيير،
/// وتغيير خزينة، وحذف سطر.
/// </summary>
public sealed class ShiftEditVoucherFeeTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftEditVoucherFeeTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid ShiftId, Guid TreasuryId, Guid MethodId,
        Guid CustomerId, Guid BookingId);

    private async Task<Fixture> SetupAsync(string suffix, decimal collectionPercent,
        decimal providerPercent)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CustomerAdvances,
            chart["1110"].Id);
        var branch = await _db.CreateBranchAsync("SEVF-B-" + suffix, "فرع عمولة التعديل " + suffix);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "SEVF-C-" + suffix, NameAr = "عميلة عمولة التعديل " + suffix });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "SEVF-T-" + suffix, NameAr = "خزينة عمولة التعديل " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            CollectionFeePercent = collectionPercent, CollectionFeeAccountId = chart["5490"].Id,
            ProviderFeePercent = providerPercent, ProviderFeeAccountId = chart["5420"].Id
        }, actor.UserId);
        var methodId = (await _db.TreasuryRepo.ListMethodsAsync(treasuryId)).First().Id;
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { BranchId = branch, NormalShift = true });
        var bookingId = Guid.CreateVersion7();
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id, total_amount)
            VALUES (@id, @branch, current_date, 'confirmed', @customer, 5000)
            """, new { id = bookingId, branch, customer = customer.Id });
        return new Fixture(branch, shift.Id, treasuryId, methodId, customer.Id, bookingId);
    }

    private async Task<(Guid VoucherId, List<Guid> LineIds)> SeedVoucherAsync(Fixture f,
        string status, params (decimal Amount, decimal Fee)[] lines)
    {
        var actor = await _db.AdminActorAsync();
        var voucherId = Guid.CreateVersion7();
        var lineIds = new List<Guid>();
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO vouchers (id, branch_id, doc_date, doc_no, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, fee_total,
                provider_fee_total, shift_id, created_by)
            VALUES (@id, @branch, current_date, 'RCV-SEVF', 'draft', 'receipt', 'C', @customer,
                    'عميلة', @treasury, @total, @fee, @providerFee, @shift, @user)
            """, new { id = voucherId, branch = f.Branch, status, customer = f.CustomerId,
                treasury = f.TreasuryId, total = lines.Sum(l => l.Amount),
                fee = lines.Sum(l => l.Fee), providerFee = 15m, shift = f.ShiftId,
                user = actor.UserId });
        var no = 0;
        foreach (var line in lines)
        {
            var lineId = Guid.CreateVersion7();
            lineIds.Add(lineId);
            await c.ExecuteAsync("""
                INSERT INTO voucher_lines (id, voucher_id, line_no, treasury_method_id, amount,
                    fee_amount)
                VALUES (@id, @voucher, @no, @method, @amount, @fee)
                """, new { id = lineId, voucher = voucherId, no = ++no, method = f.MethodId,
                    amount = line.Amount, fee = line.Fee });
        }
        if (status != "draft")
            await c.ExecuteAsync("UPDATE vouchers SET status = @status WHERE id = @id",
                new { status, id = voucherId });
        await c.ExecuteAsync("""
            INSERT INTO booking_payments (booking_id, voucher_id, amount)
            VALUES (@booking, @voucher, @amount)
            """, new { booking = f.BookingId, voucher = voucherId,
                amount = lines.Sum(l => l.Amount - l.Fee) });
        return (voucherId, lineIds);
    }

    private static async Task<(decimal Total, decimal Fee, decimal ProviderFee, decimal Paid)>
        ReadAsync(Guid voucherId)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        return await c.QuerySingleAsync<(decimal, decimal, decimal, decimal)>("""
            SELECT v.total_amount, v.fee_total, v.provider_fee_total,
                   COALESCE((SELECT SUM(amount) FROM booking_payments
                             WHERE voucher_id = v.id), 0)
            FROM vouchers v WHERE v.id = @id
            """, new { id = voucherId });
    }

    [Fact]
    public async Task Editing_posted_amount_recalculates_both_fees_and_customer_paid()
    {
        var actor = await _db.AdminActorAsync();
        // 1,000 × النسبة ÷ (100 + النسبة) = 10، والمزود 1.5% = 15.
        var f = await SetupAsync("1", 100m / 99m, 1.5m);
        var (voucherId, lineIds) = await SeedVoucherAsync(f, "posted", (1000m, 10m));

        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineIds[0], Field = "amount", NewValue = "2000"
        });

        var after = await ReadAsync(voucherId);
        Assert.Equal(2000m, after.Total);
        Assert.Equal(20m, after.Fee);
        Assert.Equal(30m, after.ProviderFee);
        Assert.Equal(1980m, after.Paid); // حساب العميلة: الصافي بعد عمولتها

        // قيد فرق المرحّل بالصافي: (2000−20) − (1000−10) = 990.
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        var diff = await c.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(total_debit), 0) FROM journal_entries
            WHERE source_type = 'review_adjustment' AND source_id = @id
            """, new { id = voucherId });
        Assert.Equal(990m, diff);

        // تقرير الشفت: المحصّل 2,000، سطر العمولة صافي 30−20=10، المتوقع 1,970.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, f.ShiftId);
        var feeLine = Assert.Single(report.Expenses,
            e => e.Description.Contains("عمولة التحصيل"));
        Assert.Equal(10m, feeLine.Amount);
        Assert.Equal(1970m, Assert.Single(report.CashCounts,
            x => x.TreasuryId == f.TreasuryId).ExpectedCash);
    }

    [Fact]
    public async Task Saving_without_changing_amount_repairs_stale_fees()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2", 100m / 99m, 1.5m);
        // سطر قديم بعمولتين على مبلغ سابق: الحفظ بنفس الرقم يصلحه.
        var (voucherId, lineIds) = await SeedVoucherAsync(f, "draft", (1000m, 4m));

        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineIds[0], Field = "amount", NewValue = "1000"
        });

        var after = await ReadAsync(voucherId);
        Assert.Equal(1000m, after.Total);
        Assert.Equal(10m, after.Fee);
        Assert.Equal(15m, after.ProviderFee);
        Assert.Equal(990m, after.Paid);
    }

    [Fact]
    public async Task Changing_treasury_and_deleting_line_recalculate_on_remaining()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var f = await SetupAsync("3", 0m, 0m);
        var otherTreasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(otherTreasuryId, new TreasuryInput
        {
            BranchId = f.Branch, Code = "SEVF-T-3B", NameAr = "خزينة بديلة",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            CollectionFeePercent = 100m / 99m, CollectionFeeAccountId = chart["5490"].Id,
            ProviderFeePercent = 1.5m, ProviderFeeAccountId = chart["5420"].Id
        }, actor.UserId);
        var (voucherId, lineIds) = await SeedVoucherAsync(f, "draft",
            (600m, 0m), (400m, 0m));

        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineIds[0], Field = "treasury", NewValue = otherTreasuryId.ToString()
        });
        var moved = await ReadAsync(voucherId);
        Assert.Equal(1000m, moved.Total);
        Assert.Equal(10m, moved.Fee);
        Assert.Equal(15m, moved.ProviderFee);

        await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineIds[1]
        });
        var after = await ReadAsync(voucherId);
        Assert.Equal(600m, after.Total);
        Assert.Equal(6m, after.Fee);
        Assert.Equal(9m, after.ProviderFee);
        Assert.Equal(594m, after.Paid);
    }
}
