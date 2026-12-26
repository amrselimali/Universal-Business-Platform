using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// دفعة مقدمة غير مخصصة لكل عميل وفرع لوحده (0358): إيداع مستقل،
/// وزيادة مؤكدة صراحةً فوق قيمة الحجز/التحصيل، ورصيد لا يعبر الفروع،
/// وحذف المسودة/عكس المرحّل يعيد الرصيد.
/// </summary>
public sealed class UnallocatedAdvanceTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public UnallocatedAdvanceTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid OtherBranch, Guid Warehouse,
        Partner Customer, Item Service, Guid TreasuryId, Guid MethodId, Guid ShiftId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("UA-B" + suffix, "فرع الدفعة " + suffix);
        var other = await _db.CreateBranchAsync("UA-O" + suffix, "فرع آخر " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("UA-W" + suffix, "مخزن الدفعة " + suffix,
            branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "UA-U" + suffix, NameAr = "وحدة الدفعة " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "UA-SV" + suffix, NameAr = "خدمة الدفعة " + suffix, ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "UA-C" + suffix, NameAr = "عميل الدفعة " + suffix });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "UA-T" + suffix, NameAr = "خزينة الدفعة " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { BranchId = branch, NormalShift = true });
        return new Fixture(branch, other, warehouse, customer, service, treasuryId, methodId,
            shift.Id);
    }

    private async Task<decimal> BalanceAsync(Fixture f, Guid? branch = null) =>
        await _db.BookingCollections().UnallocatedAdvanceBalanceAsync(
            await _db.AdminActorAsync(), branch ?? f.Branch, f.Customer.Id);

    [Fact]
    public async Task Standalone_deposit_is_branch_scoped_and_draft_delete_restores_balance()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("1");
        var result = await _db.BookingCollections().CollectUnallocatedAdvanceAsync(actor,
            new AdvancePaymentInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id, TreasuryId = f.TreasuryId,
                TreasuryMethodId = f.MethodId, Amount = 250
            });
        Assert.Equal(250m, await BalanceAsync(f));
        Assert.Equal(0m, await BalanceAsync(f, f.OtherBranch));
        // بند مستقل في رصيد العميلة بتقرير الشفت وشاشة الخدمات المحجوزة.
        var shiftBalance = await _db.TreasuryService()
            .GetShiftCustomerBalanceAsync(actor, f.ShiftId, f.Customer.Id);
        Assert.Equal(250m, shiftBalance.UnallocatedAdvanceAmount);
        var bookedBalance = await _db.Reservations()
            .GetCustomerServiceBalanceAsync(actor, f.Branch, f.Customer.Id);
        Assert.Equal(250m, bookedBalance.UnallocatedAdvanceAmount);
        Assert.Equal(0m, bookedBalance.TotalUnpaidAmount);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var voucher = await connection.QuerySingleAsync<(string ReceiptType, Guid? ShiftId)>(
            "SELECT receipt_type, shift_id FROM vouchers WHERE id = @id",
            new { id = result.VoucherId });
        Assert.Equal(VoucherReceiptTypes.UnallocatedAdvance, voucher.ReceiptType);
        Assert.NotNull(voucher.ShiftId);

        await _db.Pos().DeleteReceiptAsync(actor, result.VoucherId);
        Assert.Equal(0m, await BalanceAsync(f));
    }

    [Fact]
    public async Task Checkout_excess_requires_explicit_amount_and_only_excess_is_unallocated()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        PosCheckoutInput Input(decimal advance) => new()
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id, WarehouseId = f.Warehouse,
            DocDate = DateTime.Today, UnallocatedAdvanceAmount = advance,
            Lines = { new PosLineInput { ItemId = f.Service.Id, UnitId = f.Service.BaseUnitId,
                Quantity = 1, UnitPrice = 300 } },
            Payments = { new PosPaymentInput { TreasuryId = f.TreasuryId,
                TreasuryMethodId = f.MethodId, Amount = 450 } }
        };

        // زيادة صامتة بلا تأكيد صريح تُرفض.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Pos().CheckoutAsync(actor, Input(0)));

        var receipt = await _db.Pos().CheckoutAsync(actor, Input(150));
        Assert.Equal(150m, receipt.UnallocatedAdvanceAmount);
        Assert.Equal(150m, await BalanceAsync(f));
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(300m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(amount),0) FROM booking_payments WHERE booking_id = @id",
            new { id = receipt.BookingId }));

        // عكس الإيصال المرحّل يعيد رصيد الدفعة غير المخصصة لصفر.
        await _db.Pos().DeleteReceiptAsync(actor, receipt.Vouchers.Single().VoucherId);
        Assert.Equal(0m, await BalanceAsync(f));
    }

    [Fact]
    public async Task Use_as_payment_method_in_checkout_and_collection_never_double_uses()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("4");
        await _db.BookingCollections().CollectUnallocatedAdvanceAsync(actor,
            new AdvancePaymentInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                TreasuryId = f.TreasuryId, TreasuryMethodId = f.MethodId, Amount = 250
            });

        // استخدام جزئي في حجز عرض جديد بلا نقدي: ينقص الرصيد ويُسدد الحجز.
        var receipt = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = f.Branch, CustomerId = f.Customer.Id, WarehouseId = f.Warehouse,
            DocDate = DateTime.Today, UnallocatedAdvanceUseAmount = 100,
            Lines = { new PosLineInput { ItemId = f.Service.Id,
                UnitId = f.Service.BaseUnitId, Quantity = 1, UnitPrice = 300 } }
        });
        Assert.Equal(100m, receipt.UnallocatedAdvanceUseAmount);
        Assert.Equal(150m, await BalanceAsync(f));
        Assert.Equal(0m, await BalanceAsync(f, f.OtherBranch));
        var outstanding = await _db.BookingCollections()
            .ListOutstandingAsync(actor, f.Branch, f.Customer.Id);
        Assert.Equal(200m, outstanding.Single().RemainingAmount);

        // أكثر من الرصيد يُرفض ولا يستهلك شيئاً.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingCollections().CollectAsync(actor, new BookingCollectionInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                DocDate = DateTime.Today, UnallocatedAdvanceUseAmount = 151,
                Lines = { new BookingCollectionLineInput
                    { BookingId = receipt.BookingId, Amount = 200 } }
            }));
        Assert.Equal(150m, await BalanceAsync(f));

        // تحصيل مختلط: 50 نقدي + 150 من الرصيد يقفل الحجز والرصيد صفر.
        var result = await _db.BookingCollections().CollectAsync(actor,
            new BookingCollectionInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id,
                DocDate = DateTime.Today, UnallocatedAdvanceUseAmount = 150,
                Lines = { new BookingCollectionLineInput
                    { BookingId = receipt.BookingId, Amount = 200 } },
                Payments = { new PosPaymentInput { TreasuryId = f.TreasuryId,
                    TreasuryMethodId = f.MethodId, Amount = 50 } }
            });
        Assert.Equal(150m, result.UnallocatedAdvanceUseAmount);
        Assert.Equal(0m, await BalanceAsync(f));
        Assert.Empty(await _db.BookingCollections()
            .ListOutstandingAsync(actor, f.Branch, f.Customer.Id));
    }

    [Fact]
    public async Task Collection_excess_is_tagged_and_permission_is_independent()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("3");
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = f.Branch, BookingDate = DateTime.Today, CustomerId = f.Customer.Id,
            Lines = { new BookingLineInput { ItemId = f.Service.Id,
                UnitId = f.Service.BaseUnitId, WarehouseId = f.Warehouse,
                Quantity = 1, UnitPrice = 200 } }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);

        var result = await _db.BookingCollections().CollectAsync(actor,
            new BookingCollectionInput
            {
                BranchId = f.Branch, CustomerId = f.Customer.Id, DocDate = DateTime.Today,
                UnallocatedAdvanceAmount = 80,
                Lines = { new BookingCollectionLineInput
                    { BookingId = booking.Id, Amount = 200 } },
                Payments = { new PosPaymentInput { TreasuryId = f.TreasuryId,
                    TreasuryMethodId = f.MethodId, Amount = 280 } }
            });
        Assert.Equal(80m, result.UnallocatedAdvanceAmount);
        Assert.Equal(80m, await BalanceAsync(f));
        Assert.Empty(await _db.BookingCollections()
            .ListOutstandingAsync(actor, f.Branch, f.Customer.Id));

        // صاحب تحصيل الخدمات وحده لا يودع دفعة غير مخصصة.
        var userId = await _db.CreateUserAsync("ua-perm-3", "Test-User!2026",
            new[] { f.Branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "UA-PERM-R-3" });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        await connection.ExecuteAsync("""
            INSERT INTO role_permissions (role_id, screen_code, action_code, is_allowed, scope)
            VALUES (@roleId, @screen, @action, true, 1)
            """, new { roleId, screen = ScreenCodes.PosTerminal, action = ActionCodes.Collect });
        var collectOnly = new ActorContext
        {
            UserId = userId, Username = "ua-perm-3", CurrentBranchId = f.Branch,
            AllowedBranchIds = new[] { f.Branch }, AllBranchIds = new[] { f.Branch }
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.BookingCollections().CollectUnallocatedAdvanceAsync(collectOnly,
                new AdvancePaymentInput
                {
                    BranchId = f.Branch, CustomerId = f.Customer.Id,
                    TreasuryId = f.TreasuryId, Amount = 10
                }));
    }
}
