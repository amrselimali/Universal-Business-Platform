using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0291 على قاعدة حقيقية: تعريف تحصيل الفرع (إيصالات القبض + صافي تسويات
/// العملاء − تسويات الدكتور الخارجي)، والفترة بتاريخ إقفال الشفت، والشفت
/// المفتوح خارج الحساب مع تنبيه، ونسبة الإدارة صفر بلا سجل ومقصوصة على فرع
/// الموظف.
/// </summary>
public sealed class PayrollBranchAdminFeeDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollBranchAdminFeeDbTests(TestDb db) => _db = db;

    private static readonly DateOnly From = new(2026, 12, 1);
    private static readonly DateOnly To = new(2026, 12, 31);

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

    private async Task<decimal> CollectionAsync(Guid branchId, Guid employeeId)
    {
        var provider = new BranchCollectionPayrollDataProvider(_db.Factory);
        return await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branchId, From, To, new PayrollDataSource()));
    }

    private sealed record Seed(Guid BranchId, Guid EmployeeId, Guid CustomerId, Guid TreasuryId);

    private async Task<Seed> SeedAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code + "-1", NameAr = $"موظف {code}", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = code + "-C", NameAr = $"عميل {code}" });
        // دليل الحسابات في بيئة الاختبار فارغ: ننشئ حساب خزينة واحد للفرع.
        var accountId = await SqlGuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, level, is_group, account_type)
            VALUES (@id, @code, @name, '/' || @code || '/', 1, false, 'asset_cash')
            RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "-ACC", name = $"خزينة {code}" });
        var treasuryId = await SqlGuidAsync("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@id, @branch, @code, @name, 'cash', @account)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch, code = code + "-T",
            name = $"خزينة {code}", account = accountId
        });
        return new Seed(branch, employeeId, customer.Id, treasuryId);
    }

    private async Task<Guid> ShiftAsync(Seed seed, string code, DateTime openedAt,
        DateTime? closedAt, string status)
    {
        var actor = await _db.AdminActorAsync();
        return await SqlGuidAsync("""
            INSERT INTO cashier_shifts (id, branch_id, treasury_id, user_id, code,
                opened_at, closed_at, status)
            VALUES (@id, @branch, @treasury, @user, @code, @opened, @closed, @status)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, treasury = seed.TreasuryId,
            user = actor.UserId, code, opened = openedAt, closed = closedAt, status
        });
    }

    private async Task ReceiptAsync(Seed seed, Guid shiftId, decimal amount, DateTime createdAt) =>
        await SqlAsync("""
            INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, shift_id, created_at)
            VALUES (@id, @branch, @no, @date, 'posted', 'receipt', 'C', @customer,
                    'عميل', @treasury, @amount, @shift, @created)
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, no = "R-" + Guid.NewGuid().ToString("N")[..6],
            date = DateOnly.FromDateTime(createdAt), customer = seed.CustomerId,
            treasury = seed.TreasuryId, amount, shift = shiftId, created = createdAt
        });

    private async Task DoctorSettlementAsync(Seed seed, decimal amount, DateTime createdAt) =>
        await SqlAsync("""
            INSERT INTO vouchers (id, branch_id, doc_no, doc_date, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount,
                is_shift_settlement, created_at)
            VALUES (@id, @branch, @no, @date, 'posted', 'payment', 'S', @customer,
                    'دكتور خارجي', @treasury, @amount, true, @created)
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, no = "P-" + Guid.NewGuid().ToString("N")[..6],
            date = DateOnly.FromDateTime(createdAt), customer = seed.CustomerId,
            treasury = seed.TreasuryId, amount, created = createdAt
        });

    private async Task SettlementAsync(Seed seed, decimal collect, decimal refund,
        DateTime createdAt)
    {
        var settlementId = await SqlGuidAsync("""
            INSERT INTO customer_account_settlements (id, branch_id, customer_id, treasury_id,
                doc_date, status, settlement_type, created_at)
            VALUES (@id, @branch, @customer, @treasury, @date, 'posted', 'refund', @created)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, customer = seed.CustomerId,
            treasury = seed.TreasuryId, date = DateOnly.FromDateTime(createdAt), created = createdAt
        });
        await SqlAsync("""
            INSERT INTO customer_account_settlement_cash_lines
                (id, settlement_id, line_no, treasury_id, amount, direction)
            VALUES (@id, @settlement, 1, @treasury, @collect, 'collect'),
                   (@id2, @settlement, 2, @treasury, @refund, 'refund')
            """, new
        {
            id = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), settlement = settlementId,
            treasury = seed.TreasuryId, collect, refund
        });
    }

    [Fact]
    public async Task Collection_is_receipts_plus_settlement_net_minus_doctor_settlements()
    {
        var seed = await SeedAsync("BA1");
        var shift = await ShiftAsync(seed, "BA1-S1", new DateTime(2026, 12, 5, 9, 0, 0),
            new DateTime(2026, 12, 5, 20, 0, 0), "closed");
        await ReceiptAsync(seed, shift, 1000m, new DateTime(2026, 12, 5, 12, 0, 0));
        await SettlementAsync(seed, collect: 200m, refund: 50m,
            createdAt: new DateTime(2026, 12, 10, 12, 0, 0));
        await DoctorSettlementAsync(seed, 100m, new DateTime(2026, 12, 12, 12, 0, 0));

        // 1000 + (200 − 50) − 100 = 1050.
        Assert.Equal(1050m, await CollectionAsync(seed.BranchId, seed.EmployeeId));
    }

    [Fact]
    public async Task Period_is_the_shift_close_date_not_the_open_date()
    {
        var seed = await SeedAsync("BA2");
        // شفت اتفتح داخل النافذة واتقفل بعدها: خارج حساب ديسمبر.
        var shift = await ShiftAsync(seed, "BA2-S1", new DateTime(2026, 12, 28, 9, 0, 0),
            new DateTime(2027, 1, 3, 20, 0, 0), "closed");
        await ReceiptAsync(seed, shift, 900m, new DateTime(2026, 12, 28, 12, 0, 0));

        Assert.Equal(0m, await CollectionAsync(seed.BranchId, seed.EmployeeId));
    }

    [Fact]
    public async Task Open_shift_is_excluded_and_reported_with_its_own_code()
    {
        var seed = await SeedAsync("BA3");
        var shift = await ShiftAsync(seed, "BA3-S1", new DateTime(2026, 12, 20, 9, 0, 0),
            null, "open");
        await ReceiptAsync(seed, shift, 700m, new DateTime(2026, 12, 20, 12, 0, 0));

        var provider = new BranchCollectionPayrollDataProvider(_db.Factory);
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            seed.EmployeeId, seed.BranchId, From, To, new PayrollDataSource()));

        Assert.Equal(0m, total);
        var note = Assert.Single(provider.DrainNotes());
        Assert.StartsWith(PayrollBranchAdminFee.OpenShiftIssueCode, note);
        // التنبيه لا يمنع الدورة: المزود رجع رقماً ولم يرمِ استثناء.
        Assert.Empty(provider.DrainNotes());
    }

    [Fact]
    public async Task Rate_is_zero_without_a_row_and_the_row_percent_otherwise()
    {
        var seed = await SeedAsync("BA4");
        var provider = new BranchAdminRatePayrollDataProvider(_db.Factory);
        var query = new PayrollProviderQuery(seed.EmployeeId, seed.BranchId, From, To,
            new PayrollDataSource());

        Assert.Equal(0m, await provider.ReadAsync(query));

        await new PayrollCommissionRepository(_db.Factory).SaveBranchAdminRateAsync(
            new PayrollBranchAdminRate
            {
                EmployeeId = seed.EmployeeId, BranchId = seed.BranchId, Percent = 5m,
                IsActive = true
            }, null);
        Assert.Equal(5m, await provider.ReadAsync(query));
    }

    [Fact]
    public async Task Rate_never_reads_another_branch_or_an_inactive_row()
    {
        var seed = await SeedAsync("BA5");
        var otherBranch = await _db.CreateBranchAsync("BA5-O", "فرع آخر");
        var repo = new PayrollCommissionRepository(_db.Factory);
        await repo.SaveBranchAdminRateAsync(new PayrollBranchAdminRate
        {
            EmployeeId = seed.EmployeeId, BranchId = otherBranch, Percent = 9m, IsActive = true
        }, null);
        var provider = new BranchAdminRatePayrollDataProvider(_db.Factory);

        // النسبة على فرع آخر لا تُقرأ لفرع الموظف.
        Assert.Equal(0m, await provider.ReadAsync(new PayrollProviderQuery(
            seed.EmployeeId, seed.BranchId, From, To, new PayrollDataSource())));

        await repo.SaveBranchAdminRateAsync(new PayrollBranchAdminRate
        {
            EmployeeId = seed.EmployeeId, BranchId = seed.BranchId, Percent = 7m,
            IsActive = false
        }, null);
        Assert.Equal(0m, await provider.ReadAsync(new PayrollProviderQuery(
            seed.EmployeeId, seed.BranchId, From, To, new PayrollDataSource())));
    }

    [Fact]
    public async Task Rate_waits_for_its_effective_date()
    {
        var seed = await SeedAsync("BA6");
        await new PayrollCommissionRepository(_db.Factory).SaveBranchAdminRateAsync(
            new PayrollBranchAdminRate
            {
                EmployeeId = seed.EmployeeId, BranchId = seed.BranchId, Percent = 3m,
                IsActive = true, EffectiveFrom = new DateOnly(2027, 1, 1)
            }, null);
        var provider = new BranchAdminRatePayrollDataProvider(_db.Factory);

        Assert.Equal(0m, await provider.ReadAsync(new PayrollProviderQuery(
            seed.EmployeeId, seed.BranchId, From, To, new PayrollDataSource())));
        Assert.Equal(3m, await provider.ReadAsync(new PayrollProviderQuery(
            seed.EmployeeId, seed.BranchId, new DateOnly(2027, 1, 1),
            new DateOnly(2027, 1, 31), new PayrollDataSource())));
    }

    [Fact]
    public async Task Many_managers_per_branch_are_all_kept_independently()
    {
        var seed = await SeedAsync("BA7");
        var repo = new PayrollCommissionRepository(_db.Factory);
        var percentages = new[] { 5m, 2.5m, 1m, 0.75m, 10m, 3m, 4m, 6m, 8m, 12m, 1.5m, 2m };
        foreach (var percent in percentages)
        {
            var employeeId = Guid.CreateVersion7();
            var actor = await _db.AdminActorAsync();
            await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
            {
                Code = "BA7-" + Guid.NewGuid().ToString("N")[..6], NameAr = "مدير",
                BranchId = seed.BranchId, HireDate = new DateTime(2025, 1, 1), IsActive = true
            }, actor.UserId);
            await repo.SaveBranchAdminRateAsync(new PayrollBranchAdminRate
            {
                EmployeeId = employeeId, BranchId = seed.BranchId, Percent = percent,
                IsActive = true
            }, null);
        }

        var rates = await repo.ListBranchAdminRatesAsync();
        Assert.Equal(percentages.Length, rates.Count(x => x.BranchId == seed.BranchId));
        // مفيش حد أقصى لعدد المديرين ولا سقف على المجموع: 56.75٪ هنا ولا حاجة اتقصّت.
        Assert.Equal(percentages.Sum(),
            rates.Where(x => x.BranchId == seed.BranchId).Sum(x => x.Percent));
    }
}
