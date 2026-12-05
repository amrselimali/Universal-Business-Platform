using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من ShiftDeferredPostingTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ShiftDeferredPostingTests
{
    /// <summary>
    /// إيراد «التنفيذ المباشر» من نقطة البيع (مدين عميل / دائن إيراد) لا يجب أن يصل للأستاذ
    /// أثناء الشفت المفتوح، ويُرحَّل مع «اعتماد المراجعة» فقط.
    /// </summary>
    [Fact]
    public async Task Pos_direct_execution_revenue_waits_for_shift_review()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("5");
        var warehouse = await _db.CreateWarehouseAsync("DEF-W-5", "مخزن مباشر 5", f.Branch);
        var item = await _db.CreateItemAsync("DEF-IT-5", "خدمة مباشرة 5");
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE items SET execution_mode = @mode, item_type = 'SERVICE' WHERE id = @id",
                new { mode = ItemExecutionModes.Direct, id = item.Id });
        }

        var receipt = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = f.Branch, CustomerId = f.CustomerId, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines =
            {
                new PosLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 2, UnitPrice = 150
                }
            }
        });
        Assert.True(receipt.Executed);
        var revenueAccount = f.Chart["4100"].Id;
        var receivableAccount = f.Chart["1110"].Id;

        // أثناء الشفت: لا إيراد ولا ذمم في الأستاذ (القيود مسودة مقيّدة بالشفت).
        Assert.Equal(0m, await GlCreditAsync(revenueAccount, f.Branch));
        Assert.Equal(0m, await GlBalanceAsync(receivableAccount, f.Branch));
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var drafts = await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM journal_entries WHERE branch_id = @branchId " +
                "AND source_type = 'execution' AND status = 'draft' AND shift_id = @shiftId",
                new { branchId = f.Branch, shiftId = f.ShiftId });
            Assert.True(drafts > 0);
        }

        await _db.TreasuryService().CloseShiftAsync(actor, f.ShiftId,
            new List<ShiftCashCountInput> { new() { TreasuryId = f.TreasuryId, CountedCash = 0 } });

        // بين الإغلاق و«اعتماد المراجعة»: يبقى كل شيء مسودة أيضًا (لا تسرّب للأستاذ).
        var late = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = f.Branch, CustomerId = f.CustomerId, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines =
            {
                new PosLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 1, UnitPrice = 100
                }
            }
        });
        Assert.True(late.Executed);
        Assert.Equal(0m, await GlCreditAsync(revenueAccount, f.Branch));

        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        // بعد الاعتماد: الإيراد والذمم ظهرت في الأستاذ (300 + 100).
        Assert.Equal(400m, await GlCreditAsync(revenueAccount, f.Branch));
        Assert.Equal(400m, await GlBalanceAsync(receivableAccount, f.Branch));
    }

    /// <summary>
    /// شبكة الأمان/الإصلاح: «ترحيل المسودات المعلّقة» يُرحّل أي قيد/سند مسودة بقي على شفتات
    /// الفرع التي تم اعتماد مراجعتها (بيانات عالقة من خلل سابق) — 0221.
    /// </summary>
    [Fact]
    public async Task Repair_action_posts_leftover_drafts_of_reviewed_shifts()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("R1");
        await _db.TreasuryService().CloseShiftAsync(actor, f.ShiftId,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 0 } });
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        // سند + قيد «مسودة» عالقان داخل نافذة الشفت المُعتمد (لم يُرحَّلا وقت الاعتماد).
        var voucherId = Guid.CreateVersion7();
        var entryId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO vouchers (id, branch_id, voucher_type, doc_date, treasury_id, status,
                    total_amount, party_type, party_id, party_name, created_at, created_by, shift_id)
                SELECT @id, @branch, 'receipt', @docDate, @treasury, 'draft', 50, 'C',
                       @customer, 'عميل شبكة الأمان', s.opened_at, @user, s.id
                FROM cashier_shifts s WHERE s.id = @shift;

                INSERT INTO journal_entries (id, journal_id, branch_id, entry_date, reference,
                    description, status, source_type, source_id, total_debit, total_credit,
                    created_by, created_at, shift_id)
                SELECT @entryId, j.id, @branch, @docDate, 'LOCK-1', 'قيد عالق', 'draft',
                       'voucher', @id, 50, 50, @user, s.opened_at, s.id
                FROM journals j, cashier_shifts s
                WHERE j.journal_type = 'cash' AND j.is_active AND s.id = @shift
                ORDER BY j.sort_order LIMIT 1;

                INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, debit, credit,
                    customer_id, branch_id, entry_date)
                VALUES (gen_random_uuid(), @entryId, 1, @acc1, 50, 0, NULL, @branch, @docDate),
                       (gen_random_uuid(), @entryId, 2, @acc2, 0, 50, @customer, @branch, @docDate);
                """, new
            {
                id = voucherId, entryId, branch = f.Branch, docDate = DateTime.Today,
                treasury = f.TreasuryId, user = actor.UserId, shift = f.ShiftId,
                customer = f.CustomerId, acc1 = f.Chart["1101"].Id, acc2 = f.Chart["1110"].Id
            });
        }

        var posted = await _db.TreasuryService().PostLeftoverDraftsAsync(actor, f.Branch);
        Assert.True(posted >= 1);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = entryId }));
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM vouchers WHERE id = @id", new { id = voucherId }));
    }
}
