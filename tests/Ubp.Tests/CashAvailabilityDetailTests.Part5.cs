using Dapper;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حالة فودافون كاش بالمعادي: شفت مقفول تحت المراجعة معدوده
/// 5,633.70 ومسودات محسومة في العدّ (400 + 247) وقيد مسودة
/// ‎-900‎ وسندا قبض 900 و600 قبل العدّ، فكان المتاح بلا شفت
/// ‎-647‎ بمعادلة الأستاذ. بعد الإصلاح أول المدة آخر معدود
/// والمتاح حوله، ومصروف 1.00 بلا شفت مفتوح يُقبل. وتفصيل
/// السندات بلا قيد في معادلة الأستاذ يقفل على رقمه: السند الفائت
/// المربوط بشفت مغلق تحت المراجعة مستبعد من الرقم والتفصيل معاً.
/// </summary>
public sealed partial class CashAvailabilityDetailTests
{
    [Fact]
    public async Task No_shift_after_count_available_is_counted_cash()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("10");
        var cash = f.Chart["1101"].Id;
        var shifts = _db.TreasuryService();
        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 5633.70m } });

        // بنود ما قبل العدّ كما كانت حية، مؤرخة قبل إغلاق الشفت.
        await DraftJournalAsync(actor, f, f.Chart["5300"].Id, cash, 900,
            "تسوية حساب عميل قبل العد");
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                UPDATE journal_entries
                SET created_at = now() - interval '2 days'
                WHERE branch_id = @branch;
                INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status,
                    voucher_type, party_type, party_id, party_name,
                    treasury_id, total_amount, shift_id, created_at)
                VALUES (@v1, @branch, 'CCD-V-10A', CURRENT_DATE - 2,
                        'posted', 'receipt', 'C', @party, 'عميل تفصيل',
                        @treasury, 900, NULL, now() - interval '2 days'),
                       (@v2, @branch, 'CCD-V-10B', CURRENT_DATE - 2,
                        'posted', 'receipt', 'C', @party, 'عميل تفصيل',
                        @treasury, 600, @shift, now() - interval '2 days');
                INSERT INTO operating_expenses
                    (id, branch_id, doc_date, supplier_id, treasury_id, treasury_method_id,
                     total_amount, status, created_by, created_at)
                VALUES (@id1, @branch, CURRENT_DATE - 2, @supplier,
                        @treasury, @method, 400, 'DRAFT', @user,
                        now() - interval '2 days'),
                       (@id2, @branch, CURRENT_DATE - 1, @supplier,
                        @treasury, @method, 247, 'DRAFT', @user,
                        now() - interval '1 day')
                """, new
            {
                branch = f.Branch, shift = first.Id,
                v1 = Guid.CreateVersion7(), v2 = Guid.CreateVersion7(),
                party = Guid.CreateVersion7(),
                id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                supplier = f.Supplier.Id, treasury = f.TreasuryId, method = f.CashMethod,
                user = actor.UserId
            });
        }

        var check = await CheckAsync(actor, f);
        Assert.False(check.HasOpenShift);
        Assert.Equal(5633.70m, check.Opening);
        Assert.Equal(5633.70m, check.Available);
        Assert.Equal(0m, check.CountedDifference);
        AssertCloses(await DetailAsync(actor, f,
            CashAvailabilityKeys.OpeningTotal), 5633.70m);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.after_count_movement"), 0m);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.draft_expenses"), 0m);
        AssertCloses(await DetailAsync(actor, f,
            CashAvailabilityKeys.CountedDifference), 0m);

        // مصروف 1.00 بلا شفت مفتوح يُقبل ويحجز من المعدود وحده.
        await DraftExpenseAsync(actor, f, 1);
        check = await CheckAsync(actor, f);
        Assert.Equal(5632.70m, check.Available);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.draft_expenses"), -1m);
        AssertCloses(await DetailAsync(actor, f,
            CashAvailabilityKeys.CountedDifference), -1m);
    }

    [Fact]
    public async Task No_count_voucher_detail_excludes_missed_shift_voucher()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("11");
        var missedShift = Guid.CreateVersion7();
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync("""
                INSERT INTO cashier_shifts
                    (id, branch_id, treasury_id, user_id, code, opened_at,
                     closed_at, status, review_status, closed_by)
                VALUES (@id, @branch, @treasury, @user, 'CCD-MISSED-11',
                        now() - interval '2 days', now() - interval '1 day',
                        'closed', 'pending', @user)
                """, new
            {
                id = missedShift, branch = f.Branch,
                treasury = f.TreasuryId, user = actor.UserId
            });
        await InsertVoucherAsync(f, "CCD-V-11A", 900);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync("""
                INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status,
                    voucher_type, party_type, party_id, party_name,
                    treasury_id, total_amount, shift_id)
                VALUES (@id, @branch, 'CCD-V-11B', CURRENT_DATE, 'posted',
                    'receipt', 'C', @party, 'عميل تفصيل', @treasury, 600,
                    @shift)
                """, new
            {
                id = Guid.CreateVersion7(), branch = f.Branch,
                party = Guid.CreateVersion7(), treasury = f.TreasuryId,
                shift = missedShift
            });

        var check = await CheckAsync(actor, f);
        Assert.False(check.HasOpenShift);
        Assert.Null(check.LastCountedCash);
        Assert.Equal(900m, check.Available);
        var vouchers = await DetailAsync(actor, f,
            "treasury.cash_check.no_shift_vouchers");
        AssertCloses(vouchers, 900m);
        Assert.Equal("CCD-V-11A", Assert.Single(vouchers.Lines).DocumentNo);
    }
}
