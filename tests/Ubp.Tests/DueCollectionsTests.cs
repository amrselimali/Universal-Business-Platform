using Dapper;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// شاشة «تحصيلات مستحقة» — قراءة فقط: وضعا العرض (لكل جلسة/مجمّع)، ومعيارا
/// الظهور (المنفذ أكبر من المدفوع/أي متبقي مستحق)، وفلاتر الفرع وتاريخ تنفيذ
/// الجلسة والعميل، وعدد الجلسات المنفذة منذ شراء الخدمة شاملاً يوم الشراء.
/// </summary>
public sealed partial class DueCollectionsTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public DueCollectionsTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid CustomerId, Guid ItemId, Guid UnitId,
        Guid BookingId, Guid BookingLineId, DateTime PurchaseDate);

    /// <summary>حجز خدمة 5 × 100 = 500، بتاريخ شراء قبل 10 أيام، وعربون قابل للضبط.</summary>
    private async Task<Fixture> SetupAsync(string suffix, decimal deposit)
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("DC-B" + suffix, "فرع المستحقة " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("DC-W" + suffix,
            "مخزن المستحقة " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "DC-U" + suffix, NameAr = "وحدة " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "DC-S" + suffix, NameAr = "خدمة مستحقة " + suffix,
            ItemType = "SERVICE", DefaultPrice = 100m, BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "DC-C" + suffix, NameAr = "عميل مستحقة " + suffix });
        var purchase = DateTime.Today.AddDays(-10);

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = purchase, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = unit.Id, WarehouseId = warehouse,
                    Quantity = 5, UnitPrice = 100
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);

        Guid lineId;
        await using var connection = await _db.Factory.OpenAsync();
        lineId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
            new { id = booking.Id });
        await connection.ExecuteAsync(
            "UPDATE bookings SET deposit_amount = @deposit WHERE id = @id",
            new { deposit, id = booking.Id });
        return new Fixture(branch, customer.Id, service.Id, unit.Id, booking.Id, lineId,
            purchase);
    }

    /// <summary>جلسة تنفيذ مباشرة في الجداول (الاستعلام يقرأ posted فقط).</summary>
    private async Task ExecuteAsync(Fixture f, DateTime date, decimal qty,
        string status = "posted")
    {
        await using var connection = await _db.Factory.OpenAsync();
        var executionId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO booking_executions (branch_id, execution_date, booking_id, status)
            VALUES (@branch, @date::date, @booking, @status) RETURNING id
            """, new { branch = f.Branch, date, booking = f.BookingId, status });
        await connection.ExecuteAsync("""
            INSERT INTO booking_execution_lines
                (execution_id, booking_line_id, item_id, unit_id, quantity)
            VALUES (@execution, @line, @item, @unit, @qty)
            """, new
        {
            execution = executionId, line = f.BookingLineId, item = f.ItemId,
            unit = f.UnitId, qty
        });
        if (status == "posted")
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET delivered_qty = delivered_qty + @qty WHERE id = @line",
                new { qty, line = f.BookingLineId });
    }

    private async Task<IReadOnlyList<DueCollectionRow>> ListAsync(Fixture f,
        DueCollectionViewMode mode = DueCollectionViewMode.PerSession,
        DueCollectionCriterion criterion = DueCollectionCriterion.ExecutedExceedsPaid,
        Guid? branch = null, Guid? customer = null, DateTime? from = null,
        DateTime? to = null, bool useBranch = true, bool useCustomer = true)
    {
        var actor = await _db.AdminActorAsync();
        var result = await _db.SalesFinance().ListDueCollectionsAsync(actor,
            new DueCollectionsFilter
            {
                BranchId = useBranch ? branch ?? f.Branch : null,
                CustomerId = useCustomer ? customer ?? f.CustomerId : null,
                From = from,
                To = to,
                ViewMode = mode,
                Criterion = criterion
            });
        return result.Rows;
    }

    /// <summary>3 جلسات posted (يوم الشراء وبعده) + مسودة وملغاة لا تُحسبان.</summary>
    private async Task<Fixture> ThreeSessionsAsync(string suffix, decimal deposit)
    {
        var f = await SetupAsync(suffix, deposit);
        await ExecuteAsync(f, f.PurchaseDate, 1);            // يوم الشراء نفسه
        await ExecuteAsync(f, f.PurchaseDate.AddDays(2), 1);
        await ExecuteAsync(f, f.PurchaseDate.AddDays(5), 1);
        await ExecuteAsync(f, f.PurchaseDate.AddDays(6), 1, "draft");
        await ExecuteAsync(f, f.PurchaseDate.AddDays(7), 1, "cancelled");
        return f;
    }

    [Fact]
    public async Task Per_session_rows_respect_date_filter_and_count_sessions_since_purchase()
    {
        // المسدد 150، والمنفذ التراكمي 300 ⇒ المنفذ أكبر من المدفوع.
        var f = await ThreeSessionsAsync("1", deposit: 150m);

        var rows = await ListAsync(f,
            from: f.PurchaseDate.AddDays(2), to: f.PurchaseDate.AddDays(5));

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.NotNull(row.ExecutionId);
            Assert.Equal(1, row.PeriodSessionCount);
            Assert.Equal(100m, row.ExecutedValue);
            Assert.Equal(500m, row.BookingTotal);
            Assert.Equal(150m, row.PaidAmount);
            Assert.Equal(150m, row.DueForExecuted);   // 300 منفذ تراكمي − 150 مسدد
            Assert.Equal(350m, row.RemainingDue);     // 500 − 150
            // جلسة يوم الشراء تُحسب رغم أنها خارج فترة الفلتر، والمسودة/الملغاة لا.
            Assert.Equal(3, row.SessionsSincePurchase);
        });
        Assert.Equal(f.PurchaseDate.AddDays(2), rows[0].ExecutionDate.Date);
        Assert.Equal(f.PurchaseDate.AddDays(5), rows[1].ExecutionDate.Date);
    }

    [Fact]
    public async Task Aggregated_row_groups_period_sessions_per_booked_service()
    {
        var f = await ThreeSessionsAsync("2", deposit: 150m);

        var rows = await ListAsync(f, mode: DueCollectionViewMode.Aggregated,
            from: f.PurchaseDate, to: f.PurchaseDate.AddDays(5));

        var row = Assert.Single(rows);
        Assert.Null(row.ExecutionId);
        Assert.Equal(3, row.PeriodSessionCount);
        Assert.Equal(3, row.SessionsSincePurchase);
        Assert.Equal(3m, row.ExecutedQty);
        Assert.Equal(300m, row.ExecutedValue);
        Assert.Equal(f.PurchaseDate, row.FirstExecutionDate.Date);
        Assert.Equal(f.PurchaseDate.AddDays(5), row.ExecutionDate.Date);
        Assert.Equal(150m, row.DueForExecuted);
        Assert.Equal(350m, row.RemainingDue);
    }

    [Fact]
    public async Task Criterion_options_differ_when_executed_is_below_paid()
    {
        // المسدد 400، والمنفذ 100 فقط، والمتبقي على الحجز 100.
        var f = await SetupAsync("3", deposit: 400m);
        await ExecuteAsync(f, f.PurchaseDate, 1);

        var executedCriterion = await ListAsync(f);
        Assert.Empty(executedCriterion);

        var anyRemaining = await ListAsync(f,
            criterion: DueCollectionCriterion.AnyRemainingDue);
        var row = Assert.Single(anyRemaining);
        Assert.Equal(0m, row.DueForExecuted);
        Assert.Equal(100m, row.RemainingDue);
        Assert.Equal(1, row.SessionsSincePurchase);
    }

    [Fact]
    public async Task Branch_and_customer_filters_exclude_other_rows()
    {
        var f = await ThreeSessionsAsync("4", deposit: 0m);
        var otherBranch = await _db.CreateBranchAsync("DC-BX4", "فرع آخر مستحقة 4");
        var otherCustomer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "DC-CX4", NameAr = "عميل آخر مستحقة 4" });

        Assert.Equal(3, (await ListAsync(f)).Count);
        Assert.Empty(await ListAsync(f, branch: otherBranch));
        Assert.Empty(await ListAsync(f, customer: otherCustomer.Id));
        // بلا فلتر فرع/عميل (سوبر أدمن) تظهر جلسات الحجز نفسه ضمن النتائج.
        var unfiltered = await ListAsync(f, useBranch: false, useCustomer: false);
        Assert.Equal(3, unfiltered.Count(r => r.BookingLineId == f.BookingLineId));
    }
}
