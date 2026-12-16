using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إيصالات التحصيل POS (0309): إشارة الاتجاه صحيحة (الاسترداد بالسالب) ووسمه،
/// والإيصالات الملغاة والمسودات مستبعدة من أي إجمالي، والمسودات ظاهرة ومعدودة بقيمتها.
/// (الشاشة بلا سطر إجمالي — أُلغِي بقرار أمْر، وهذا الاختبار يحمي قواعد الإشارة والاستبعاد.)
/// </summary>
public sealed class PosReceiptsTotalTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PosReceiptsTotalTests(TestDb db) => _db = db;

    private async Task<Guid> InsertReceiptAsync(Guid branch, Guid treasury, Guid customer,
        decimal amount, string status, string docNo, Guid? settlementId = null)
    {
        var id = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO vouchers (id, voucher_type, branch_id, doc_no, doc_date, status,
                party_type, party_id, party_name, treasury_id, total_amount, receipt_type)
            VALUES (@id, 'receipt', @branch, @docNo, current_date, @status,
                    'C', @customer, 'عميل إيصالات', @treasury, @amount, 'ADVANCE')
            """, new { id, branch, docNo, status, customer, treasury, amount });
        return id;
    }

    [Fact]
    public async Task Total_is_net_of_refunds_and_excludes_cancelled_and_draft_receipts()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("PR-B-1", "فرع إيصالات POS");

        var treasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasury, new TreasuryInput
        {
            BranchId = branch, Code = "PR-T-1", NameAr = "خزينة إيصالات",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "PR-C-1", NameAr = "عميل إيصالات" });

        // إيصال قبض مرحّل 1000، وإيصال استرداد مرحّل 300، وإيصال ملغى 500، ومسودة 200.
        var collected = await InsertReceiptAsync(branch, treasury, customer.Id, 1000m,
            "posted", "PR-R-1");
        var refunded = await InsertReceiptAsync(branch, treasury, customer.Id, 300m,
            "posted", "PR-R-2");
        await InsertReceiptAsync(branch, treasury, customer.Id, 500m, "cancelled", "PR-R-3");
        await InsertReceiptAsync(branch, treasury, customer.Id, 200m, "draft", "PR-R-4");

        // اتجاه الاسترداد يُسجَّل على سطر نقدية التسوية (direction = 'refund').
        await using (var connection = await _db.Factory.OpenAsync())
        {
            var settlementId = Guid.CreateVersion7();
            await connection.ExecuteAsync("""
                INSERT INTO customer_account_settlements (id, branch_id, customer_id, treasury_id,
                    voucher_id, doc_date, status, settlement_type, total_refund)
                VALUES (@settlementId, @branch, @customer, @treasury, @voucherId, current_date,
                        'posted', 'refund', 300)
                """, new { settlementId, branch, customer = customer.Id, treasury,
                    voucherId = refunded });
            await connection.ExecuteAsync("""
                INSERT INTO customer_account_settlement_cash_lines (settlement_id, line_no,
                    treasury_id, amount, direction)
                VALUES (@settlementId, 1, @treasury, 300, 'refund')
                """, new { settlementId, treasury });
        }

        var items = await new PosRepository(_db.Factory).ListReceiptsAsync(branch,
            DateTime.Today, DateTime.Today, 100);

        Assert.Equal(4, items.Count);
        var refundRow = Assert.Single(items, i => i.Id == refunded);
        Assert.True(refundRow.IsRefund);
        Assert.Equal(-300m, refundRow.SignedTotal);
        var collectedRow = Assert.Single(items, i => i.Id == collected);
        Assert.False(collectedRow.IsRefund);
        Assert.Equal(1000m, collectedRow.SignedTotal);

        // نفس قاعدة الإجمالي في الشاشة: بلا ملغى وبلا مسودة، والاسترداد بالسالب.
        var net = items.Where(i => i.Status is not ("cancelled" or "draft"))
            .Sum(i => i.SignedTotal);
        Assert.Equal(700m, net);
        // المسودات تبقى ظاهرة، وتُعدّ وتُقيَّم منفصلة للعرض.
        var drafts = items.Where(i => i.Status == "draft").ToList();
        Assert.Single(drafts);
        Assert.Equal(200m, drafts.Sum(i => i.Total));
    }
}
