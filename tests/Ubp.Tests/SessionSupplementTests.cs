using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// «ملحق جلسة» — 0374: بلصات ومبلغ إضافيان على جلسة منفذة بحفظ واحد،
/// بلا تغيير قيمة الحجز أو الكمية المتبقية، وإيراد كالأصل مسودة تُرحَّل
/// مع اعتماد شفتها، وسطر منفصل في تقرير الشفت، وصلاحية مستقلة.
/// </summary>
public sealed partial class SessionSupplementTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public SessionSupplementTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid Warehouse, Partner Customer,
        Booking Booking, Guid LineId, Guid TreasuryId, Guid MethodId, Guid ServiceId,
        Guid EmployeeId, Guid AssetId);

    private async Task<Fixture> SetupAsync(string suffix, decimal quantity = 1,
        decimal unitPrice = 500, decimal pay = 500, bool selfie = false)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SS-B" + suffix, "فرع الملحق " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("SS-W" + suffix,
            "مخزن الملحق " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SS-U" + suffix, NameAr = "وحدة الملحق " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SS-SV" + suffix, NameAr = "خدمة الملحق " + suffix, ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "SS-C" + suffix, NameAr = "عميلة الملحق " + suffix, Phone = "01000000001" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "SS-E" + suffix, NameAr = "دكتور الملحق " + suffix,
            BranchId = branch, IsSeller = true
        }, actor.UserId);

        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync("""
                INSERT INTO asset_categories
                    (id, code, name_ar, depreciation_method, useful_life_months, is_metered)
                VALUES (@id, @code, 'تصنيف عدّاد الملحق', 'LINEAR', 60, true)
                """, new { id = categoryId, code = "SS-AC" + suffix });
            await connection.ExecuteAsync("""
                INSERT INTO fixed_assets
                    (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered,
                     meter_type, current_meter_value)
                VALUES (@id, @code, 'جهاز الملحق', @category, @branch, current_date, 1000,
                        true, 'UNITS', 0)
                """, new { id = assetId, code = "SS-AS" + suffix, category = categoryId, branch });
            await connection.ExecuteAsync(
                "UPDATE items SET is_metered = true WHERE id = @item", new { item = service.Id });
            await connection.ExecuteAsync("""
                INSERT INTO employee_branches (employee_id, branch_id)
                VALUES (@employeeId, @branch)
                ON CONFLICT DO NOTHING
                """, new { employeeId, branch });
            if (selfie)
                await connection.ExecuteAsync("""
                    UPDATE app_settings SET selfie_item_id = @item,
                        selfie_default_employee_id = @employeeId
                    """, new { item = service.Id, employeeId });
        }

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId, WarehouseId = warehouse,
                    Quantity = quantity, UnitPrice = unitPrice
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        var lineId = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single().Id;

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "SS-T" + suffix, NameAr = "خزينة الملحق " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        if (pay > 0)
            await _db.BookingCollections().CollectAsync(actor, new BookingCollectionInput
            {
                BranchId = branch, CustomerId = customer.Id, TreasuryId = treasuryId,
                DocDate = DateTime.Today,
                Lines = { new BookingCollectionLineInput { BookingId = booking.Id, Amount = pay } },
                Payments =
                {
                    new PosPaymentInput
                    { TreasuryId = treasuryId, TreasuryMethodId = methodId, Amount = pay }
                }
            });

        return new Fixture(branch, warehouse, customer, booking, lineId, treasuryId, methodId,
            service.Id, employeeId, assetId);
    }

    private async Task<Guid> ExecuteOneAsync(Fixture f, decimal pulses = 100)
    {
        var actor = await _db.AdminActorAsync();
        var result = await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        {
            BookingLineId = f.LineId, Quantity = 1, MeteredAssetId = f.AssetId,
            MeterUnits = pulses, EmployeeId = f.EmployeeId
        });
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(
            "SELECT id FROM booking_execution_lines WHERE execution_id = @id",
            new { id = result.ExecutionId });
    }

    private BookingSessionSupplementInput Input(Fixture f, Guid originalLineId,
        decimal pulses = 50, decimal amount = 50, bool pay = true) => new()
    {
        BookingId = f.Booking.Id, LineId = f.LineId, BranchId = f.Branch,
        OriginalExecutionLineId = originalLineId, ExtraPulses = pulses, Amount = amount,
        Reason = "بلصات إضافية", TreasuryId = pay ? f.TreasuryId : null
    };

    private async Task<(decimal Due, decimal Uncollected, decimal Paid, decimal Total)>
        BalanceAsync(Fixture f)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.QuerySingleAsync<(decimal, decimal, decimal, decimal)>("""
            SELECT bal.remaining_amount, u.uncollected_value, bal.paid_amount,
                   b.total_amount
            FROM bookings b
            JOIN v_customer_booking_balances bal ON bal.booking_id = b.id
            JOIN v_customer_line_paid u ON u.booking_line_id = @lineId
            WHERE b.id = @bookingId
            """, new { bookingId = f.Booking.Id, lineId = f.LineId });
    }
}
