using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PosTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class PosTests
{
    [Fact]
    public async Task Pos_service_recipe_consumes_components_and_books_cost()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("5");
        var unit = f.Item.BaseUnitId;
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "POS-SVC-5", NameAr = "خدمة", BaseUnitId = unit, ItemType = "SERVICE",
            DefaultPrice = 200,
            Units = { new ItemUnitInput { UnitId = unit, ConversionFactor = 1 } }
        });

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var recipeId = Guid.CreateVersion7();
        await connection.ExecuteAsync(
            "INSERT INTO service_recipes (id, item_id) VALUES (@id, @item)",
            new { id = recipeId, item = service.Id });
        await connection.ExecuteAsync("""
            INSERT INTO service_recipe_items (recipe_id, line_no, component_item_id, unit_id,
                quantity, consumption_mode)
            VALUES (@recipeId, 1, @component, @unit, 0.5, 0)
            """, new { recipeId, component = f.Item.Id, unit });

        var receipt = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id, WarehouseId = f.Warehouse,
            DocDate = DateTime.Today,
            Lines = { new PosLineInput { ItemId = service.Id, UnitId = unit, Quantity = 2 } }
        });

        Assert.Equal(400m, receipt.Total);
        Assert.Equal(9m, await _db.OnHandAsync(f.Item.Id, f.Warehouse));

        var cogs = await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit), 0) FROM journal_entry_lines l
            JOIN accounts a ON a.id = l.account_id
            WHERE a.code = '5100' AND l.entry_id IN (
                SELECT id FROM journal_entries WHERE source_type = 'stock_document'
                  AND reference = 'POS-SERVICE')
            """);
        Assert.Equal(50m, cogs);
    }
}
