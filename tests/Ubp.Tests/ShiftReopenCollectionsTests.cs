using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إعادة فتح شفت قديم لا تكرر إيصالًا في الإيراد النقدي (0362): نافذة
/// تحصيل الشفت فترات فتحه الفعلية، فإيصالات الشفت التالي لا تدخل الشفت
/// المعاد فتحه، وإيصال أثناء إعادة الفتح يدخله، وإيصال خارج أي شفت
/// يبقى خارج الرقمين، والعكسي المرتبط وسند التسوية بالسالب وجلسة
/// الموظف كما هي. دورة حياة حقيقية من الخدمة: فتح وإقفال وإعادة فتح.
/// </summary>
public sealed class ShiftReopenCollectionsTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ShiftReopenCollectionsTests(TestDb db) => _db = db;

    [Fact]
    public async Task Reopening_old_shift_does_not_duplicate_next_shift_receipts()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("RO1", "فرع RO1");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "RO1-1", NameAr = "موظف RO1", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "RO1-C", NameAr = "عميلة RO1" });

        async Task<Guid> SqlGuid(string sql, object parameters)
        {
            await using var connection = await _db.Factory.OpenAsync();
            return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
        }
        async Task Sql(string sql, object parameters)
        {
            await using var connection = await _db.Factory.OpenAsync();
            await connection.ExecuteAsync(sql, parameters);
        }

        var accountId = await SqlGuid("""
            INSERT INTO accounts (id, code, name_ar, path, level, is_group, account_type)
            VALUES (@id, 'RO1-ACC', 'خزينة RO1', '/RO1-ACC/', 1, false, 'asset_cash')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var treasuryId = await SqlGuid("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@id, @branch, 'RO1-T', 'خزينة RO1', 'cash', @account)
            RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, account = accountId });
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "RO1-U", NameAr = "جلسة RO1" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "RO1-S", NameAr = "خدمة RO1", BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 80m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });

        async Task<Guid> Receipt(string no, Guid? shift, decimal amount,
            string receiptType = "ORIGINAL") => await SqlGuid("""
            INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status, voucher_type,
                receipt_type, party_type, party_id, party_name, treasury_id,
                total_amount, shift_id, created_at)
            VALUES (@id, @branch, @no, CURRENT_DATE, 'posted', 'receipt',
                    @receiptType, 'C', @customer, 'عميلة RO1', @treasury,
                    @amount, @shift, now())
            RETURNING id
            """, new
            {
                id = Guid.CreateVersion7(), branch, no, receiptType,
                customer = customer.Id, treasury = treasuryId, amount, shift
            });

        var shifts = _db.TreasuryService();

        // الشفت أ: إيصال 100 ثم إقفال.
        var a = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await Receipt("RO1-A1", a.Id, 100m);
        await shifts.CloseShiftAsync(actor, a.Id);

        // الشفت ب: إيصال 200، سند تسوية عميلة 40 (بالسالب)، جلسة موظف 80.
        var b = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await Receipt("RO1-B1", b.Id, 200m);
        var settlementVoucher = await Receipt("RO1-B2", b.Id, 40m);
        await Sql("""
            INSERT INTO customer_account_settlements (id, branch_id, customer_id,
                treasury_id, voucher_id, doc_date, status, settlement_type, created_at)
            VALUES (@id, @branch, @customer, @treasury, @voucher, CURRENT_DATE,
                    'posted', 'refund', now())
            """, new
        {
            id = Guid.CreateVersion7(), branch, customer = customer.Id,
            treasury = treasuryId, voucher = settlementVoucher
        });
        await Sql("""
            INSERT INTO employee_sessions (id, branch_id, shift_id, customer_id,
                doc_no, session_date, employee_id, employee_name, item_id, item_name,
                unit_id, quantity, unit_price, net_amount, total_amount, account_id,
                status, created_at)
            VALUES (@id, @branch, @shift, @customer, 'RO1-ES1', CURRENT_DATE,
                    @employee, 'موظف', @item, 'خدمة', @unit, 1, 80, 80, 80,
                    @account, 'posted', now())
            """, new
        {
            id = Guid.CreateVersion7(), branch, shift = b.Id, customer = customer.Id,
            employee = employeeId, item = item.Id, unit = unit.Id, account = accountId
        });
        await shifts.CloseShiftAsync(actor, b.Id);

        // إيصال خارج أي شفت (بين إقفال ب وإعادة فتح أ): يبقى خارج الرقمين.
        await Receipt("RO1-OUT", null, 999m);

        // إعادة فتح أ: إيصال 50 أثناء إعادة الفتح يدخل أ، ثم إعادة إقفال،
        // وعكسي مرتبط بأ بعدها يدخله بالاستثناء.
        await shifts.ReopenShiftAsync(actor, a.Id, "تصحيح");
        await Receipt("RO1-A2", a.Id, 50m);
        await shifts.CloseShiftAsync(actor, a.Id);
        await Receipt("RO1-REV", a.Id, -30m, "REVERSAL");

        // أ = 100 + 50 − 30 = 120 (لا إيصالات ب ولا الخارجي)،
        // ب = 200 − 40 + 80 = 240، والمجموع 360 بلا تكرار.
        var listed = await _db.TreasuryRepo.ListShiftsAsync(branch,
            DateTime.Today, DateTime.Today, 300);
        Assert.Equal(120m, listed.Single(s => s.Id == a.Id).ReceiptsTotal);
        Assert.Equal(240m, listed.Single(s => s.Id == b.Id).ReceiptsTotal);

        var result = await _db.TreasuryRepo.GetCollectionReconciliationAsync(branch,
            DateTime.Today, DateTime.Today);
        Assert.Equal(360m, result.ShiftCollections);
        Assert.Equal(result.ShiftCollections, result.CashRevenue);
        Assert.Equal(0m, result.Difference);

        var provider = new BranchCollectionPayrollDataProvider(_db.Factory);
        var collection = await provider.ReadAsync(new PayrollProviderQuery(
            Guid.Empty, branch, DateOnly.FromDateTime(DateTime.Today),
            DateOnly.FromDateTime(DateTime.Today), new PayrollDataSource()));
        Assert.Equal(360m, collection);

        // فترتا فتح لأ: الأولى مقفلة والثانية مقفلة بعدها، ولب فترة واحدة.
        await using var connection = await _db.Factory.OpenAsync();
        var periods = await connection.QueryAsync<(Guid ShiftId, int Count)>("""
            SELECT shift_id AS ShiftId, COUNT(*)::int AS Count
            FROM shift_open_periods
            WHERE shift_id IN (@a, @b) AND closed_at IS NOT NULL
            GROUP BY shift_id
            """, new { a = a.Id, b = b.Id });
        Assert.Equal(2, periods.Single(p => p.ShiftId == a.Id).Count);
        Assert.Equal(1, periods.Single(p => p.ShiftId == b.Id).Count);
    }
}
