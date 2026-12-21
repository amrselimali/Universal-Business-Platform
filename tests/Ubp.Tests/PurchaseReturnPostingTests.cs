using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ترحيل مرتجع المشتريات المستقل (PurchaseReturnRepository) ينشئ قيد يومية
/// بنوع مصدر purchase_return — كان يفشل بقيد ck_journal_entries_source_type
/// قبل ترحيل 0285 لأن القيمة لم تكن في قائمة الأنواع المسموحة.
/// </summary>
public sealed class PurchaseReturnPostingTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PurchaseReturnPostingTests(TestDb db) => _db = db;

    [Fact]
    public async Task Purchase_return_posts_and_creates_journal_entry()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("PR-B-1", "فرع مرتجع");
        var warehouse = await _db.CreateWarehouseAsync("PR-W-1", "مخزن مرتجع", branch);
        var category = await _db.ItemCategoryRepo.CreateAsync(new ItemCategoryInput
        { Code = "PR-CAT-1", NameAr = "تصنيف مرتجع" });
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "PR-U-1", NameAr = "وحدة مرتجع" });
        var tax = await _db.MasterData().SaveTaxAsync(actor, null, 0,
            new TaxInput { Code = "PR-VAT-1", NameAr = "ضريبة 14%", Rate = 14m });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "PR-IT-1", NameAr = "صنف مرتجع", CategoryId = category.Id,
            BaseUnitId = unit.Id, TaxId = tax.Id,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await _db.AccountingSettings().SaveCategoryAccountAsync(actor, new ItemCategoryAccountInput
        {
            CategoryId = category.Id, InventoryAccountId = chart["1120"].Id,
            CogsAccountId = chart["5100"].Id
        });
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "PR-SUP-1", NameAr = "مورد مرتجع" });

        var invoiceId = Guid.CreateVersion7();
        await _db.CommercialRepo.CreateDraftAsync(invoiceId, new CommercialDocumentInput
        {
            DocType = CommercialDocTypes.PurchaseInvoice, BranchId = branch,
            WarehouseId = warehouse, DocDate = DateTime.Today, SupplierId = supplier.Id,
            Lines =
            {
                new CommercialDocumentLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, ConversionFactor = 1,
                    Quantity = 10, UnitPrice = 100, TaxId = tax.Id
                }
            }
        }, actor.UserId);
        var invoice = await _db.CommercialRepo.PostAsync(invoiceId, actor.UserId, false);
        Guid originalLineId;
        await using (var lookup = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await lookup.OpenAsync();
            originalLineId = await lookup.ExecuteScalarAsync<Guid>(
                "SELECT id FROM commercial_document_lines WHERE document_id = @id",
                new { id = invoice.Id });
        }

        var created = await _db.PurchaseReturns().CreateAsync(actor, new PurchaseReturnInput
        {
            BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
            OriginalDocumentId = invoice.Id,
            Lines =
            {
                new PurchaseReturnLineInput
                {
                    OriginalLineId = originalLineId, ItemId = item.Id,
                    UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 4, UnitPrice = 100
                }
            }
        });

        var draftRows = await _db.PurchaseReturns().ListAsync(
            actor, branch, null, PurchaseReturnStatuses.Draft, DateTime.Today, DateTime.Today);
        Assert.Contains(draftRows, r => r.Id == created.Id);
        var outsideDate = await _db.PurchaseReturns().ListAsync(
            actor, branch, null, null, DateTime.Today.AddDays(1), null);
        Assert.DoesNotContain(outsideDate, r => r.Id == created.Id);

        var posted = await _db.PurchaseReturns().PostAsync(actor, created.Id);

        Assert.Equal(PurchaseReturnStatuses.Posted, posted.Status);
        var postedRows = await _db.PurchaseReturns().ListAsync(
            actor, branch, null, PurchaseReturnStatuses.Posted, DateTime.Today, DateTime.Today);
        Assert.Contains(postedRows, r => r.Id == created.Id);
        var stillDraft = await _db.PurchaseReturns().ListAsync(
            actor, branch, null, PurchaseReturnStatuses.Draft, DateTime.Today, DateTime.Today);
        Assert.DoesNotContain(stillDraft, r => r.Id == created.Id);
        Assert.NotNull(posted.JournalEntryId);
        Assert.Equal(6m, await _db.OnHandAsync(item.Id, warehouse));

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var entry = await connection.QuerySingleAsync<(string SourceType, decimal Debit, decimal Credit)>(
            "SELECT source_type, total_debit, total_credit FROM journal_entries WHERE id = @id",
            new { id = posted.JournalEntryId });
        Assert.Equal("purchase_return", entry.SourceType);
        Assert.Equal(entry.Debit, entry.Credit);
        Assert.True(entry.Debit > 0);
    }
}
