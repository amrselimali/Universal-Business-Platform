using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>فك قفل الكمية والسعر للجزء غير المحول من الرصيد الافتتاحي بعد تحويل جزئي.</summary>
public sealed partial class CustomerOpeningBalanceEditTests
{
    [Fact]
    public async Task Partial_transfer_unlocks_quantity_and_price_for_the_remainder_only()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, serviceB) = await SetupAsync(suffix);
        var input = CustomerInput("عميل تحويل جزئي " + suffix, category, branch, Phone("043"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 5, UnitPrice = 100, PaidAmount = 500 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var recipientInput = CustomerInput("عميل مستلم " + suffix, category, branch, Phone("044"));
        recipientInput.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 2, UnitPrice = 100, PaidAmount = 200 });
        var recipient = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, recipientInput);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        var recipientLine = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, recipient.Id));

        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET transferred_qty = 2, reserved_qty = 3 WHERE id = @id",
                new { id = line.BookingLineId });

        line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.False(line.IsEditable);
        Assert.True(line.CanEditQuantityPrice);
        Assert.Equal(2m, line.MinQuantity);

        // كمية دون المحول مرفوضة صراحة، وتغيير الخدمة يبقى مقفولًا.
        var below = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = service.Id,
                        Quantity = 1, UnitPrice = 100, PaidAmount = 100
                    }
                }));
        Assert.Equal("validation.opening_balance_quantity_below_used", below.Code);
        var serviceChange = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = serviceB.Id,
                        Quantity = 5, UnitPrice = 100, PaidAmount = 500
                    }
                }));
        Assert.Equal("validation.opening_balance_locked", serviceChange.Code);

        // 5 حُوّلت منها 2: تعديل الكمية إلى 4 والسعر إلى 120، والمحجوز الباقي 2.
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = service.Id,
                    Quantity = 4, UnitPrice = 120, PaidAmount = 480
                }
            });
        Assert.Equal(1, result.Updated);
        Assert.Equal(480m, result.NewTotal);

        await using var check = await _db.Factory.OpenAsync();
        var stored = await check.QuerySingleAsync<(decimal Qty, decimal Price, decimal Reserved,
            decimal Transferred)>(
            "SELECT quantity, unit_price, reserved_qty, transferred_qty " +
            "FROM booking_lines WHERE id = @id", new { id = line.BookingLineId });
        Assert.Equal((4m, 120m, 2m, 2m), stored);
        var recipientStored = await check.QuerySingleAsync<(decimal Qty, decimal Price,
            decimal Reserved, decimal Total, decimal Deposit)>(
            "SELECT l.quantity, l.unit_price, l.reserved_qty, b.total_amount, b.deposit_amount " +
            "FROM booking_lines l JOIN bookings b ON b.id = l.booking_id WHERE l.id = @id",
            new { id = recipientLine.BookingLineId });
        Assert.Equal((2m, 100m, 2m, 200m, 200m), recipientStored);
    }

    [Fact]
    public async Task Full_transfer_stays_locked()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل تحويل كلي " + suffix, category, branch, Phone("045"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 2, UnitPrice = 100, PaidAmount = 200 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET transferred_qty = 2, reserved_qty = 0 WHERE id = @id",
                new { id = line.BookingLineId });

        line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.False(line.CanEditQuantityPrice);
        var locked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = service.Id,
                        Quantity = 3, UnitPrice = 120, PaidAmount = 200
                    }
                }));
        Assert.Equal("validation.opening_balance_locked", locked.Code);
    }

    /// <summary>
    /// تغيير الصنف وحده — بنفس الكمية ونفس السعر — لا بد أن يُحفظ. كان كشف التغيير
    /// يتجاهل الصنف فيمر الحفظ بلا أي كتابة وتظهر رسالة نجاح والصنف كما هو.
    /// </summary>
    [Fact]
    public async Task Service_change_alone_is_saved_with_the_same_quantity_and_price()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, serviceB) = await SetupAsync(suffix);
        var input = CustomerInput("عميل تغيير الصنف " + suffix, category, branch, Phone("045"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 950, PaidAmount = 0 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(service.Id, line.ServiceId);

        // الصنف فقط هو المختلف: نفس الكمية ونفس السعر ونفس المستحق.
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = serviceB.Id,
                    Quantity = 1, UnitPrice = 950, PaidAmount = 0
                }
            });

        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(0m, result.ValueDifference);
        Assert.Equal(0m, result.CashDifference);

        await using var connection = await _db.Factory.OpenAsync();
        var saved = await connection.QuerySingleAsync<(Guid ItemId, decimal Qty, decimal Price,
            decimal Reserved)>("""
            SELECT item_id, quantity, unit_price, reserved_qty
            FROM booking_lines WHERE id = @id
            """, new { id = line.BookingLineId });
        Assert.Equal(serviceB.Id, saved.ItemId);
        Assert.Equal(1m, saved.Qty);
        Assert.Equal(950m, saved.Price);
        Assert.Equal(1m, saved.Reserved);

        // إعادة فتح الشاشة: الصنف الجديد هو اللي يظهر.
        var reopened = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(serviceB.Id, reopened.ServiceId);
        Assert.Equal(serviceB.NameAr, reopened.ServiceName);
    }

    /// <summary>
    /// حالة فرح يسري: صف رصيد افتتاحي نُفّذت جلسته ثم أُلغيت، فبقي تنفيذ ملغي
    /// (أصلي وعكسي) مربوطًا بالحجز ومنع مسح الصف بخطأ قاعدة بيانات. المسح ينجح
    /// الآن، وتنفيذ مرحّل معكوس يبقى مقفلًا برسالة واضحة ولا يُمس.
    /// </summary>
    [Fact]
    public async Task Remove_line_with_only_cancelled_execution_succeeds_and_posted_stays_locked()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, serviceB) = await SetupAsync(suffix);
        var input = CustomerInput("عميلة تنفيذ ملغي " + suffix, category, branch, Phone("046"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 200, PaidAmount = 0 });
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = serviceB.Id, Quantity = 1, UnitPrice = 0, PaidAmount = 0 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var lines = await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id);
        var removed = lines.Single(l => l.ServiceId == service.Id);
        var kept = lines.Single(l => l.ServiceId == serviceB.Id);

        await using (var connection = await _db.Factory.OpenAsync())
        {
            var unitId = await connection.ExecuteScalarAsync<Guid>(
                "SELECT unit_id FROM booking_lines WHERE id = @id",
                new { id = removed.BookingLineId });
            var originalId = Guid.NewGuid();
            await connection.ExecuteAsync("""
                INSERT INTO booking_executions
                    (id, branch_id, execution_date, booking_id, status, execution_type,
                     is_reversed)
                VALUES (@id, @branch, CURRENT_DATE, @booking, 'cancelled', 'ORIGINAL', true)
                """, new { id = originalId, branch, booking = removed.BookingId });
            await connection.ExecuteAsync("""
                INSERT INTO booking_execution_lines
                    (execution_id, booking_line_id, item_id, unit_id, quantity, unit_price,
                     net_amount, total_amount)
                VALUES (@execution, @line, @item, @unit, 1, 200, 200, 200)
                """, new { execution = originalId, line = removed.BookingLineId,
                    item = service.Id, unit = unitId });
            var reversalId = Guid.NewGuid();
            await connection.ExecuteAsync("""
                INSERT INTO booking_executions
                    (id, branch_id, execution_date, booking_id, status, execution_type,
                     parent_execution_id)
                VALUES (@id, @branch, CURRENT_DATE, @booking, 'cancelled', 'REVERSAL',
                        @parent)
                """, new { id = reversalId, branch, booking = removed.BookingId,
                    parent = originalId });
            await connection.ExecuteAsync("""
                INSERT INTO booking_execution_lines
                    (execution_id, booking_line_id, item_id, unit_id, quantity, unit_price,
                     net_amount, total_amount)
                VALUES (@execution, @line, @item, @unit, -1, 200, -200, -200)
                """, new { execution = reversalId, line = removed.BookingLineId,
                    item = service.Id, unit = unitId });
        }

        var listed = await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id);
        Assert.True(listed.Single(l => l.BookingLineId == removed.BookingLineId).IsEditable);

        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = kept.BookingLineId, ServiceId = kept.ServiceId,
                    Quantity = 1, UnitPrice = 0, PaidAmount = 0
                }
            });
        Assert.Equal(1, result.Removed);
        Assert.Equal(0m, result.NewTotal);

        await using (var connection = await _db.Factory.OpenAsync())
        {
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM bookings WHERE id = @id",
                new { id = removed.BookingId }));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM booking_executions WHERE booking_id = @id",
                new { id = removed.BookingId }));
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM bookings WHERE id = @id",
                new { id = kept.BookingId }));
        }

        // تنفيذ مرحّل معكوس (منفذ صفر بعد العكس) لا يُحذف: الصف مقفل برسالة واضحة.
        var postedInput = CustomerInput("عميلة تنفيذ مرحل " + suffix, category, branch,
            Phone("047"));
        postedInput.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 200, PaidAmount = 0 });
        var postedCustomer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer,
            postedInput);
        var postedLine = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, postedCustomer.Id));
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync("""
                INSERT INTO booking_executions
                    (branch_id, execution_date, booking_id, status, execution_type,
                     is_reversed)
                VALUES (@branch, CURRENT_DATE, @booking, 'posted', 'ORIGINAL', true)
                """, new { branch, booking = postedLine.BookingId });

        var locked = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, postedCustomer.Id));
        Assert.False(locked.IsEditable);
        Assert.Equal("opening_balances.lock_execution", locked.LockReasonKey);
        var keptResult = await _db.Partners().UpdateOpeningBalancesAsync(actor,
            PartnerKind.Customer, postedCustomer.Id,
            Array.Empty<PartnerOpeningBalanceEditLine>());
        Assert.Equal(0, keptResult.Removed);
        await using (var connection = await _db.Factory.OpenAsync())
        {
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM bookings WHERE id = @id",
                new { id = postedLine.BookingId }));
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*)::int FROM booking_executions WHERE booking_id = @id",
                new { id = postedLine.BookingId }));
        }
    }
}
