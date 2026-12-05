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
    [Fact]
    public async Task Paid_edit_after_collection_is_capped_by_service_value_less_receipts()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل سقف المسدد " + suffix, category, branch, Phone("029"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 2, UnitPrice = 100, PaidAmount = 50 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "OBEC" + suffix, NameAr = "خزينة السقف " + suffix,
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
        Assert.True(line.CanEditPaid);
        Assert.Equal(100m, line.MaxPaidAmount);   // 200 قيمة − 100 إيصال

        // تجاوز السقف مرفوض.
        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                        Quantity = 2, UnitPrice = 100, PaidAmount = 150
                    }
                }));
        Assert.Equal("validation.paid_exceeds_total", over.Code);

        // تعديل الكمية بعد التحصيل ممنوع.
        var structural = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                        Quantity = 3, UnitPrice = 100, PaidAmount = 50
                    }
                }));
        Assert.Equal("validation.opening_balance_locked", structural.Code);

        // حتى السقف مسموح: المسدد الكلي = قيمة الخدمة، ولا يبقى مستحق.
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = 2, UnitPrice = 100, PaidAmount = 100
                }
            });
        Assert.Equal(1, result.Updated);
        Assert.Equal(50m, result.CashDifference);

        Assert.Empty(await _db.BookingCollections()
            .ListOutstandingAsync(actor, branch, customer.Id));
        await using var check = await _db.Factory.OpenAsync();
        var deposit = await check.ExecuteScalarAsync<decimal>(
            "SELECT deposit_amount FROM bookings WHERE id = @id", new { id = line.BookingId });
        Assert.Equal(100m, deposit);
    }

    /// <summary>
    /// الأرصدة الافتتاحية حجوزات خدمات وليست مواعيد عملاء: مصدرها `opening`
    /// فتُستبعد تلقائيًا من شاشة «حجز موعد» وطبعها، وتبقى في شاشة بنود الأرصدة
    /// والخدمات المحجوزة — 0104/0217.
    /// </summary>
    [Fact]
    public async Task Opening_balance_is_not_listed_as_an_appointment_booking()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, _) = await SetupAsync(suffix);
        var input = CustomerInput("عميل فصل المواعيد " + suffix, category, branch, Phone("031"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 120, PaidAmount = 20 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        var repo = new BookingRepository(_db.Factory);
        var unfiltered = await repo.ListAsync(new BookingFilter
        {
            BranchIds = new[] { branch }
        }, new PageRequest { PageSize = 50 });
        var opening = Assert.Single(unfiltered.Items, b => b.CustomerId == customer.Id);
        Assert.Equal(BookingSources.OpeningBalance, opening.Source);

        // شاشة «حجز موعد» تصفّي مصدر manual فقط — لا تعرض أرصدة التكويد.
        var appointments = await repo.ListAsync(new BookingFilter
        {
            BranchIds = new[] { branch }, Source = BookingSources.Manual
        }, new PageRequest { PageSize = 50 });
        Assert.DoesNotContain(appointments.Items, b => b.CustomerId == customer.Id);

        // حماية إضافية لأي قائمة مواعيد لا تصفّي المصدر صراحةً.
        var excluded = await repo.ListAsync(new BookingFilter
        {
            BranchIds = new[] { branch }, ExcludeOpeningBalances = true
        }, new PageRequest { PageSize = 50 });
        Assert.DoesNotContain(excluded.Items, b => b.CustomerId == customer.Id);

        // يبقى بندًا افتتاحيًا ظاهرًا في شاشته الخاصة (حجز خدمة لا موعد).
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));
        Assert.Equal(120m, line.TotalAmount);
    }

    /// <summary>
    /// المسدد يفتح للتعديل في كل الحالات — حتى بعد التسوية أو تحويل الخدمة — بنفس منطق
    /// الرصيد الافتتاحي: تحديث deposit_amount فقط بلا أي قيد محاسبي، وينعكس في كل الشاشات.
    /// </summary>
    [Fact]
    public async Task Paid_edit_stays_open_after_settlement_and_transfer()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, serviceB) = await SetupAsync(suffix);
        var input = CustomerInput("عميل مسدد مقفول " + suffix, category, branch, Phone("041"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 2, UnitPrice = 100, PaidAmount = 50 });
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = serviceB.Id, Quantity = 2, UnitPrice = 100, PaidAmount = 50 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);

        var lines = await _db.Partners().ListOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id);
        Assert.Equal(2, lines.Count);
        // بند مسوّى (استُهلكت كميته) وبند محوَّل — كلاهما مقفول بنيويًا.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET settled_qty = 1 WHERE id = @id",
                new { id = lines.Single(l => l.ServiceId == service.Id).BookingLineId });
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET transferred_qty = 1 WHERE id = @id",
                new { id = lines.Single(l => l.ServiceId == serviceB.Id).BookingLineId });
        }

        // إعادة القراءة بعد الحركتين: البند مقفول بنيويًا والمسدد يبقى مفتوحًا.
        lines = await _db.Partners().ListOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id);
        var settled = lines.Single(l => l.ServiceId == service.Id);
        var transferred = lines.Single(l => l.ServiceId == serviceB.Id);
        Assert.False(settled.IsEditable);
        Assert.Equal("opening_balances.lock_settled", settled.LockReasonKey);
        Assert.Equal("opening_balances.lock_transferred", transferred.LockReasonKey);
        Assert.True(settled.CanEditPaid);
        Assert.True(transferred.CanEditPaid);
        Assert.Equal(200m, settled.MaxPaidAmount);
        var journalsBefore = await CountAsync("journal_entries");
        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = settled.BookingLineId, ServiceId = settled.ServiceId,
                    Quantity = settled.Quantity, UnitPrice = settled.UnitPrice,
                    PaidAmount = 150
                },
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = transferred.BookingLineId,
                    ServiceId = transferred.ServiceId, Quantity = transferred.Quantity,
                    UnitPrice = transferred.UnitPrice, PaidAmount = 120
                }
            });

        Assert.Equal(2, result.Updated);
        Assert.Equal(170m, result.CashDifference); // 270 − 100
        Assert.Equal(journalsBefore, await CountAsync("journal_entries"));
        Assert.Equal(150m, await ScalarAsync<decimal>(
            "SELECT deposit_amount FROM bookings WHERE id = @id", new { id = settled.BookingId }));
        Assert.Equal(120m, await ScalarAsync<decimal>(
            "SELECT deposit_amount FROM bookings WHERE id = @id",
            new { id = transferred.BookingId }));
    }

    /// <summary>حد المسدد في الحجز متعدد البنود = إجمالي الحجز ناقص الإيصالات.</summary>
    [Fact]
    public async Task Paid_edit_uses_the_whole_booking_total_on_a_multi_line_booking()
    {
        var suffix = Unique();
        var actor = await _db.AdminActorAsync();
        var (branch, category, service, serviceB) = await SetupAsync(suffix);
        var input = CustomerInput("عميل متعدد البنود " + suffix, category, branch, Phone("042"));
        input.OpeningBalances.Add(new ServiceOpeningBalanceInput
        { ServiceId = service.Id, Quantity = 1, UnitPrice = 100, PaidAmount = 40 });
        var customer = await _db.Partners().CreateAsync(actor, PartnerKind.Customer, input);
        var line = Assert.Single(await _db.Partners().ListOpeningBalancesAsync(actor,
            PartnerKind.Customer, customer.Id));

        // بند ثانٍ على نفس الحجز (بيانات قديمة/مرحّلة) => إجمالي الحجز 300.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                INSERT INTO booking_lines (booking_id, line_no, item_id, unit_id, warehouse_id,
                    quantity, unit_price, net_amount, tax_amount, total_amount, reserved_qty)
                SELECT @booking, 2, @item, l.unit_id, l.warehouse_id, 2, 100, 200, 0, 200, 2
                FROM booking_lines l WHERE l.id = @line
                """, new { booking = line.BookingId, item = serviceB.Id,
                    line = line.BookingLineId });
            await connection.ExecuteAsync(
                "UPDATE bookings SET total_amount = 300 WHERE id = @id",
                new { id = line.BookingId });
        }

        var rows = await _db.Partners().ListOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.CanEditPaid));
        Assert.All(rows, r => Assert.Equal(300m, r.MaxPaidAmount));

        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer, customer.Id,
                new[]
                {
                    new PartnerOpeningBalanceEditLine
                    {
                        BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                        Quantity = line.Quantity, UnitPrice = line.UnitPrice, PaidAmount = 350
                    }
                }));
        Assert.Equal("validation.paid_exceeds_total", over.Code);

        var result = await _db.Partners().UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
            customer.Id, new[]
            {
                new PartnerOpeningBalanceEditLine
                {
                    BookingLineId = line.BookingLineId, ServiceId = line.ServiceId,
                    Quantity = line.Quantity, UnitPrice = line.UnitPrice, PaidAmount = 300
                }
            });
        Assert.Equal(1, result.Updated);
        Assert.Equal(300m, await ScalarAsync<decimal>(
            "SELECT deposit_amount FROM bookings WHERE id = @id", new { id = line.BookingId }));
    }

    private async Task<int> CountAsync(string table)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<int>(
            $"SELECT count(*)::int FROM {table}");
    }

    private async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<T>(sql, args);
    }
}
