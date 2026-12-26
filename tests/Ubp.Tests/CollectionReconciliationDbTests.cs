using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// مطابقة «الإيراد النقدي × تحصيلات الشفتات» على قاعدة حقيقية بفترة
/// 24/11–23/12/2026 فيها المكونات السبعة كلها حاضرة (إيصال في نافذة
/// معروضة غير مرتبط بمقفول، إيصال مقفول خارج النوافذ، تكرار بين شفتين
/// متداخلتين، تسويات عملاء بسند وسطور نقدية، تسوية دكتور خارجي، جلسات
/// موظفين، تحميلات): بقرار 2026-12-26 الرقمان بمنطق واحد فمتساويان
/// والفرق والمكونات صفر، ومزوّد تحصيل الفرع يقرأ الرقم نفسه.
/// </summary>
public sealed class CollectionReconciliationDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public CollectionReconciliationDbTests(TestDb db) => _db = db;

    private async Task<Guid> SqlGuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    [Fact]
    public async Task Cash_revenue_equals_shift_collections_with_all_seven_components_present()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("CR1", "فرع CR1");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "CR1-1", NameAr = "موظف CR1", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "CR1-C", NameAr = "عميلة CR1" });
        var accountId = await SqlGuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, level, is_group, account_type)
            VALUES (@id, 'CR1-ACC', 'خزينة CR1', '/CR1-ACC/', 1, false, 'asset_cash')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var treasuryId = await SqlGuidAsync("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@id, @branch, 'CR1-T', 'خزينة CR1', 'cash', @account)
            RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, account = accountId });

        async Task<Guid> Shift(string code, DateTime opened, DateTime? closed,
            string status) => await SqlGuidAsync("""
            INSERT INTO cashier_shifts (id, branch_id, treasury_id, user_id, code,
                opened_at, closed_at, status)
            VALUES (@id, @branch, @treasury, @user, @code, @opened, @closed, @status)
            RETURNING id
            """, new
            {
                id = Guid.CreateVersion7(), branch, treasury = treasuryId,
                user = actor.UserId, code, opened, closed, status
            });

        // A معروض ومقفول داخل الفترة، C متداخل معه، B معروض مفتوح،
        // D مقفول داخل الفترة لكن فُتح قبلها فغير معروض،
        // E معروض ومقفول بعد الفترة.
        var a = await Shift("CR1-A", new DateTime(2026, 11, 25, 9, 0, 0),
            new DateTime(2026, 11, 25, 20, 0, 0), "closed");
        var c = await Shift("CR1-C", new DateTime(2026, 11, 25, 12, 0, 0),
            new DateTime(2026, 11, 25, 22, 0, 0), "closed");
        var b = await Shift("CR1-B", new DateTime(2026, 12, 23, 9, 0, 0),
            null, "open");
        var d = await Shift("CR1-D", new DateTime(2026, 11, 20, 9, 0, 0),
            new DateTime(2026, 11, 24, 20, 0, 0), "closed");
        var e = await Shift("CR1-E", new DateTime(2026, 12, 22, 9, 0, 0),
            new DateTime(2026, 12, 28, 20, 0, 0), "closed");
        _ = c;

        async Task<Guid> Voucher(string no, string type, Guid? shift, decimal amount,
            DateTime created, bool doctorSettlement = false) => await SqlGuidAsync("""
            INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, shift_id,
                is_shift_settlement, created_at)
            VALUES (@id, @branch, @no, @date, 'posted', @type, 'C', @customer,
                    'عميلة CR1', @treasury, @amount, @shift, @doctor, @created)
            RETURNING id
            """, new
            {
                id = Guid.CreateVersion7(), branch, no,
                date = DateOnly.FromDateTime(created), type, customer = customer.Id,
                treasury = treasuryId, amount, shift, doctor = doctorSettlement, created
            });

        await Voucher("CR1-R1", "receipt", a, 1000m, new DateTime(2026, 11, 25, 10, 0, 0));
        await Voucher("CR1-R3", "receipt", d, 300m, new DateTime(2026, 11, 24, 10, 0, 0));
        await Voucher("CR1-R4", "receipt", a, 200m, new DateTime(2026, 11, 25, 13, 0, 0));
        var settlementVoucher = await Voucher("CR1-R5", "receipt", a, 400m,
            new DateTime(2026, 11, 25, 10, 30, 0));
        await Voucher("CR1-R6", "receipt", e, 700m, new DateTime(2026, 12, 22, 10, 0, 0));
        await Voucher("CR1-P1", "payment", null, 120m,
            new DateTime(2026, 12, 12, 12, 0, 0), doctorSettlement: true);

        async Task Settlement(Guid? voucherId, string direction, decimal cash,
            DateTime created)
        {
            var settlementId = await SqlGuidAsync("""
                INSERT INTO customer_account_settlements (id, branch_id, customer_id,
                    treasury_id, voucher_id, doc_date, status, settlement_type, created_at)
                VALUES (@id, @branch, @customer, @treasury, @voucher, @date, 'posted',
                        'refund', @created)
                RETURNING id
                """, new
                {
                    id = Guid.CreateVersion7(), branch, customer = customer.Id,
                    treasury = treasuryId, voucher = voucherId,
                    date = DateOnly.FromDateTime(created), created
                });
            await SqlAsync("""
                INSERT INTO customer_account_settlement_cash_lines
                    (id, settlement_id, line_no, treasury_id, amount, direction)
                VALUES (@id, @settlement, 1, @treasury, @cash, @direction)
                """, new
            {
                id = Guid.CreateVersion7(), settlement = settlementId,
                treasury = treasuryId, cash, direction
            });
        }

        await Settlement(settlementVoucher, "refund", 150m,
            new DateTime(2026, 12, 10, 12, 0, 0));
        await Settlement(null, "collect", 250m, new DateTime(2026, 12, 11, 12, 0, 0));

        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "CR1-U", NameAr = "جلسة CR1" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "CR1-S", NameAr = "خدمة CR1", BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 80m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        async Task Session(string code, Guid shift, decimal amount, DateTime created) =>
            await SqlAsync("""
                INSERT INTO employee_sessions (id, branch_id, shift_id, customer_id,
                    doc_no, session_date, employee_id, employee_name, item_id, item_name,
                    unit_id, quantity, unit_price, net_amount, total_amount, account_id,
                    status, created_at)
                VALUES (@id, @branch, @shift, @customer, @doc, @date, @employee, 'موظف',
                        @item, 'خدمة', @unit, 1, @amount, @amount, @amount, @account,
                        'posted', @created)
                """, new
            {
                id = Guid.CreateVersion7(), branch, shift, customer = customer.Id,
                doc = code, date = DateOnly.FromDateTime(created),
                employee = employeeId, item = item.Id, unit = unit.Id, amount,
                account = accountId, created
            });
        await Session("CR1-ES1", b, 80m, new DateTime(2026, 12, 23, 11, 0, 0));
        await Session("CR1-ES2", d, 60m, new DateTime(2026, 11, 24, 11, 0, 0));

        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, doc_no, booking_date, status,
                customer_id, source, total_amount, created_at)
            VALUES (@id, @branch, 'CR1-BK', '2026-11-25', 'confirmed', @customer,
                    'manual', 90, '2026-11-25 12:00')
            RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, customer = customer.Id });
        await SqlAsync("""
            INSERT INTO booking_charges (id, branch_id, shift_id, booking_id, customer_id,
                doc_no, doc_date, charge_kind, employee_id, employee_name,
                employee_charge_type, debit_account_id, credit_account_id, amount,
                status, created_at)
            VALUES (@id, @branch, @shift, @booking, @customer, 'CR1-BC1', '2026-11-25',
                    'employee', @employee, 'موظف', 'employee_sessions', @account,
                    @account, 90, 'draft', '2026-11-25 16:00')
            """, new
        {
            id = Guid.CreateVersion7(), branch, shift = a, booking = bookingId,
            customer = customer.Id, employee = employeeId, account = accountId
        });

        var result = await _db.TreasuryRepo.GetCollectionReconciliationAsync(branch,
            new DateTime(2026, 11, 24), new DateTime(2026, 12, 23));

        // تحصيلات الشفتات: A ‏800 + C ‏200 + B ‏80 + E ‏700 = 1780،
        // والإيراد النقدي الرقم نفسه حرفيًا، والفرق والمكونات صفر.
        Assert.Equal(1780m, result.ShiftCollections);
        Assert.Equal(result.ShiftCollections, result.CashRevenue);
        Assert.Equal(0m, result.Difference);
        Assert.Equal(0m, result.ComponentsTotal);
        Assert.Equal(CollectionReconciliationKeys.All.Length, result.Components.Count);
        Assert.All(result.Components, c =>
        {
            Assert.Equal(0m, c.Amount);
            Assert.Empty(c.Lines);
        });

        // مزوّد تحصيل الفرع (الإيراد النقدي وأساس رسم الإدارة) يقرأ
        // الرقم نفسه لنفس الفرع والفترة.
        var provider = new BranchCollectionPayrollDataProvider(_db.Factory);
        var collection = await provider.ReadAsync(new PayrollProviderQuery(
            Guid.Empty, branch, new DateOnly(2026, 11, 24),
            new DateOnly(2026, 12, 23), new PayrollDataSource()));
        Assert.Equal(result.ShiftCollections, collection);
    }
}
