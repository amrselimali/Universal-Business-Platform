using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من CustomerOpeningBalanceEditTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class CustomerOpeningBalanceEditTests
{
    /// <summary>
    /// حالة الشاشة الحقيقية: رفع **الإجمالي** و**المسدد** في نفس الحفظ
    /// (4600 × 0.43 = 1978 ثم تعديل السعر ليصبح 2000 والمسدد 2000) — الحد الأقصى
    /// يُحسب من الإجمالي الجديد فلا يُرفض.
    /// </summary>
    [Fact]
    public async Task Raising_the_total_and_the_paid_in_the_same_save_is_accepted()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل رفع الإجمالي " + suffix, category, branch, Phone("032"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 4600, UnitPrice = 0.43m, PaidAmount = 0 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(1978m, line.TotalAmount);

        // تعديل السعر ليصبح الإجمالي 2000 ورفع المسدد إلى 2000 في نفس الحفظ.
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = 4600, UnitPrice = 0.4347826086956522m, PaidAmount = 2000m
                }
            });

        Assert.Equal(2000m, result.NewTotal);
        Assert.Equal(2000m, result.NewPaid);
        Assert.Equal(22m, result.ValueDifference);
        Assert.Equal(2000m, result.CashDifference);

        await using var connection = await _db.Factory.OpenAsync();
        var booking = await connection.QuerySingleAsync<(decimal Total, decimal Deposit)>(
            "SELECT total_amount, deposit_amount FROM bookings WHERE id = @id",
            new { id = line.BookingId });
        Assert.Equal(2000m, booking.Total);
        Assert.Equal(2000m, booking.Deposit);
    }

    /// <summary>
    /// تعديل سعر الوحدة إلى القيمة الظاهرة يُسجَّل كتغيير فعلي (Updated = 1)
    /// ولا يُعيده النظام للسعر الأصلي فيحفظ «بتغير 0».
    /// </summary>
    [Fact]
    public async Task Editing_the_price_is_saved_and_never_reported_as_zero_changes()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل تغيير السعر " + suffix, category, branch, Phone("033"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 3, UnitPrice = 666.666666666667m, PaidAmount = 0 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(2000m, line.TotalAmount);

        var edited = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = line.Quantity, UnitPrice = 666.67m, PaidAmount = line.PaidAmount
                }
            });

        Assert.Equal(1, edited.Updated);
        Assert.Equal(0, edited.Added);
        Assert.Equal(2000.01m, edited.NewTotal);
        Assert.Equal(0.01m, edited.ValueDifference);

        await using var connection = await _db.Factory.OpenAsync();
        var stored = await connection.QuerySingleAsync<(decimal Price, decimal Total)>(
            "SELECT l.unit_price, b.total_amount FROM booking_lines l " +
            "JOIN bookings b ON b.id = l.booking_id WHERE l.id = @id",
            new { id = line.BookingLineId });
        Assert.Equal(666.67m, stored.Price);
        Assert.Equal(2000.01m, stored.Total);
    }

    [Fact]
    public async Task Edit_is_locked_after_collection()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل قفل التحصيل " + suffix, category, branch, Phone("023"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 100, PaidAmount = 0 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "OBET" + suffix, NameAr = "خزينة " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);

        var before = Assert.Single(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        await _db.BookingCollections().CollectAsync(actor, new BookingCollectionInput
        {
            BranchId = branch, CustomerId = customer.Id, DocDate = DateTime.Today,
            Lines = { new BookingCollectionLineInput { BookingId = before.BookingId, Amount = 100 } },
            Payments =
            {
                new PosPaymentInput { TreasuryId = treasuryId, TreasuryMethodId = methodId, Amount = 100 }
            }
        });

        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.False(line.IsEditable);
        Assert.Equal("opening_balances.lock_collected", line.LockReasonKey);

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                        Quantity = 2, UnitPrice = 100, PaidAmount = 0
                    }
                }));
        Assert.Equal("validation.opening_balance_locked", error.Code);
    }

    [Fact]
    public async Task Edit_requires_its_own_permission_and_supports_add_and_remove()
    {
        var suffix = Unique();
        var (branch, category, service, serviceB) = await SetupAsync(suffix);
        var username = "obe-" + suffix;
        var userId = await _db.CreateUserAsync(username, "Passw0rd!2026", new[] { branch });
        await SetPermissionsAsync(userId, ActionCodes.View, ActionCodes.Add,
            ActionCodes.AddOpeningBalances);
        var actor = LimitedActor(userId, username, branch);

        var input = CustomerInput("عميل صلاحية التعديل " + suffix, category, branch, Phone("025"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 100, PaidAmount = 0 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        // بدون صلاحية «تعديل الأرصدة الافتتاحية»: القراءة والتعديل ممنوعان.
        await Assert.ThrowsAsync<ForbiddenException>(() => _db.Partners()
            .ListOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id));
        await Assert.ThrowsAsync<ForbiddenException>(() => _db.Partners()
            .UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                Array.Empty<PartnerOpeningBalanceEditLine>()));

        // بصلاحية التعديل: إضافة خدمة ثانية وحذف الأولى في حفظ واحد.
        await SetPermissionsAsync(userId, ActionCodes.View, ActionCodes.EditOpeningBalances);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                { ServiceId = serviceB.Id, Quantity = 4, UnitPrice = 25, PaidAmount = 20 }
            });

        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Removed);
        Assert.Equal(100m, result.NewTotal);
        Assert.Equal(20m, result.NewPaid);

        await using var connection = await _db.Factory.OpenAsync();
        var deleted = await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM bookings WHERE id = @id", new { id = line.BookingId });
        Assert.Equal(0, deleted);

        var added = await connection.QuerySingleAsync<(Guid Id, bool IsOpening, decimal Total)>(
            "SELECT id, is_opening_balance, total_amount FROM bookings " +
            "WHERE customer_id = @customerId AND is_opening_balance",
            new { customerId = customer.Id });
        Assert.True(added.IsOpening);
        Assert.Equal(100m, added.Total);
        var serviceId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT item_id FROM booking_lines WHERE booking_id = @id", new { id = added.Id });
        Assert.Equal(serviceB.Id, serviceId);
    }

    [Fact]
    public async Task Paid_only_edit_stays_allowed_after_execution()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل مسدد منفذ " + suffix, category, branch, Phone("027"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 100, PaidAmount = 20 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));

        // محاكاة تنفيذ كامل: الكمية صُرفت والحجز أصبح completed.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET delivered_qty = 1, reserved_qty = 0 WHERE id = @id",
                new { id = line.BookingLineId });
            await connection.ExecuteAsync(
                "UPDATE bookings SET status = 'completed' WHERE id = @id", new { id = line.BookingId });
        }

        var locked = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.False(locked.IsEditable);
        Assert.Equal("opening_balances.lock_executed", locked.LockReasonKey);
        Assert.True(locked.CanEditPaid);
        Assert.Equal(100m, locked.MaxPaidAmount);

        // تعديل الكمية ممنوع بعد التنفيذ.
        var blocked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                        Quantity = 2, UnitPrice = 100, PaidAmount = 20
                    }
                }));
        Assert.Equal("validation.opening_balance_locked", blocked.Code);

        // تعديل المسدد فقط مسموح وينعكس في التحصيلات.
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = 1, UnitPrice = 100, PaidAmount = 80
                }
            });
        Assert.Equal(1, result.Updated);
        Assert.Equal(80m, result.NewPaid);
        Assert.Equal(60m, result.CashDifference);

        var outstanding = Assert.Single(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        Assert.Equal(80m, outstanding.PaidAmount);
        Assert.Equal(20m, outstanding.RemainingAmount);

        await using var check = await _db.Factory.OpenAsync();
        var deposit = await check.ExecuteScalarAsync<decimal>(
            "SELECT deposit_amount FROM bookings WHERE id = @id", new { id = line.BookingId });
        Assert.Equal(80m, deposit);
        var quantity = await check.ExecuteScalarAsync<decimal>(
            "SELECT quantity FROM booking_lines WHERE id = @id", new { id = line.BookingLineId });
        Assert.Equal(1m, quantity);
    }

}
