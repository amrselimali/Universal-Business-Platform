using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تغيير عميلة عملية التنفيذ المباشر من «تعديل بيانات الشفت»: النقل
/// الكامل للحجز والتنفيذ وإيصال التحصيل والقيود للعميلة الصحيحة بلا
/// حركة خزينة ولا ازدواج، في الشفت المفتوح والمقفول بانتظار المراجعة
/// والمعتمد (لقطته المجمدة لا تُمس وقيد النقل في الشفت المفتوح الحالي).
/// </summary>
public sealed class ShiftEditCustomerCellTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ShiftEditCustomerCellTests(TestDb db) => _db = db;

    private sealed record Scenario(Guid Branch, Guid ShiftId, Guid WrongId, Guid CorrectId,
        Guid ExecutionId, Guid LineId);

    private async Task<Scenario> DirectSaleAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync($"{code}-B", $"فرع {code}");
        var warehouse = await _db.CreateWarehouseAsync($"{code}-W", $"مخزن {code}", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = $"{code}-U", NameAr = $"وحدة {code}" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = $"{code}-IT", NameAr = "صنف تنفيذ مباشر", ItemType = "SERVICE",
            ExecutionMode = ItemExecutionModes.Direct, BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var wrong = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = $"{code}-C1", NameAr = "العميلة الأولى" });
        var correct = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = $"{code}-C2", NameAr = "العميلة الصحيحة" });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = $"{code}-T", NameAr = $"خزينة {code}",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var cash = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cash, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        // بيع تنفيذ مباشر 100 مدفوع منه 60 على العميلة الأولى بالخطأ.
        await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = wrong.Id, WarehouseId = warehouse,
            DocDate = DateTime.Today,
            Lines =
            {
                new PosLineInput
                { ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 1, UnitPrice = 100 }
            },
            Payments =
            {
                new PosPaymentInput
                { TreasuryId = treasuryId, TreasuryMethodId = cash, Amount = 60 }
            }
        });
        var editable = Assert.Single(await _db.ShiftEdit().ListAsync(actor, shift.Id),
            l => l.EntityType == "booking_execution");
        Assert.True(editable.IsDirectExecution);
        Assert.Equal(wrong.Id, editable.PartyId);
        Assert.Contains("customer", editable.Fields);
        return new Scenario(branch, shift.Id, wrong.Id, correct.Id, editable.DocId,
            editable.LineId!.Value);
    }

    private async Task ChangeAsync(Scenario s)
    {
        var actor = await _db.AdminActorAsync();
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = s.ShiftId, EntityType = "booking_execution", DocId = s.ExecutionId,
            LineId = s.LineId, Field = "customer", NewValue = s.CorrectId.ToString()
        });
    }

    private static async Task<decimal> CustomerNetAsync(Guid customerId)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0) FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id AND je.status = 'posted'
            WHERE l.customer_id = @id
            """, new { id = customerId });
    }

    private async Task AssertMovedAsync(Scenario s)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        // الحجز وإيصال التحصيل باسم الصحيحة، ولا شيء باسم الأولى.
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM bookings b
            JOIN booking_executions be ON be.booking_id = b.id
            WHERE be.id = @id AND b.customer_id = @correct
            """, new { id = s.ExecutionId, correct = s.CorrectId }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM vouchers v
            JOIN booking_payments bp ON bp.voucher_id = v.id
            JOIN booking_executions be ON be.booking_id = bp.booking_id
            WHERE be.id = @id AND v.party_id = @wrong
            """, new { id = s.ExecutionId, wrong = s.WrongId }));
        // سجل الأنشطة يوثق من الأولى إلى الصحيحة.
        Assert.True(await connection.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM audit_log
                           WHERE table_name = 'shift_edits'
                             AND old_data::text LIKE '%العميلة الأولى%'
                             AND new_data::text LIKE '%العميلة الصحيحة%')
            """));
    }

    [Fact]
    public async Task Open_shift_moves_the_whole_operation()
    {
        var s = await DirectSaleAsync("SEC1");
        await ChangeAsync(s);
        await AssertMovedAsync(s);
        var actor = await _db.AdminActorAsync();
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, s.ShiftId);
        Assert.Contains(report.Lines, l => l.CustomerName == "العميلة الصحيحة");
        Assert.DoesNotContain(report.Lines, l => l.CustomerName == "العميلة الأولى");
    }

    [Fact]
    public async Task Pending_review_shift_moves_and_snapshot_regenerates()
    {
        var s = await DirectSaleAsync("SEC2");
        var actor = await _db.AdminActorAsync();
        await _db.TreasuryService().CloseShiftAsync(actor, s.ShiftId);
        await ChangeAsync(s);
        await AssertMovedAsync(s);
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, s.ShiftId);
        Assert.Contains(report.Lines, l => l.CustomerName == "العميلة الصحيحة");
        // اعتماد المراجعة يرحّل القيود باسم الصحيحة: مستحقها 40 والأولى صفر.
        await _db.TreasuryService().ReviewShiftAsync(actor, s.ShiftId);
        Assert.Equal(0m, await CustomerNetAsync(s.WrongId));
        Assert.Equal(40m, await CustomerNetAsync(s.CorrectId));
    }

    [Fact]
    public async Task Approved_shift_snapshot_untouched_and_transfer_in_current_shift()
    {
        var s = await DirectSaleAsync("SEC3");
        var actor = await _db.AdminActorAsync();
        var shifts = _db.TreasuryService();
        await shifts.CloseShiftAsync(actor, s.ShiftId);
        await shifts.ReviewShiftAsync(actor, s.ShiftId);
        Assert.Equal(40m, await CustomerNetAsync(s.WrongId));
        var next = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = s.Branch });

        await ChangeAsync(s);
        await AssertMovedAsync(s);
        // لقطة الشفت المعتمد المجمدة كما هي باسم الأولى.
        var frozen = await shifts.GetShiftReportAsync(actor, s.ShiftId);
        Assert.Contains(frozen.Lines, l => l.CustomerName == "العميلة الأولى");
        // قيد النقل مسودة في الشفت المفتوح الحالي؛ باعتماده ينتقل الصافي.
        await shifts.CloseShiftAsync(actor, next.Id);
        await shifts.ReviewShiftAsync(actor, next.Id);
        Assert.Equal(0m, await CustomerNetAsync(s.WrongId));
        Assert.Equal(40m, await CustomerNetAsync(s.CorrectId));
    }
}
