using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 2 — العمولات وأجر الجلسة (0287) على قاعدة حقيقية بعد كل
/// الترحيلات: إيقاف غير المحصّل وإفراجه بعد التحصيل بلا ازدواج، تعليق
/// الصنف غير المدرج ثم احتسابه بعد إدراجه، تغلب الاستثناء، وصرف أجر
/// جلسة بقيد مصروف/خزينة بلا خصم مرتب.
/// </summary>
public sealed class PayrollCommissionPhase2DbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCommissionPhase2DbTests(TestDb db) => _db = db;

    private PayrollCommissionRepository Repo() => new(_db.Factory);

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

    private sealed record Seed(Guid BranchId, Guid EmployeeId, Guid CustomerId,
        Guid WarehouseId, Guid PayrollItemId);

    private async Task<Seed> SeedAsync(string code)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var warehouse = await _db.CreateWarehouseAsync(code + "-W", $"مخزن {code}", branch);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code + "-1", NameAr = $"موظف {code}", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = code + "-C", NameAr = $"عميل {code}" });
        var payrollItemId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'عمولة تنفيذ', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_COMM" });
        return new Seed(branch, employeeId, customer.Id, warehouse, payrollItemId);
    }

    private async Task<Guid> ExecutionAsync(Seed seed, string itemCode, DateOnly date,
        decimal quantity, decimal meterUnits, decimal revenue, decimal bookingTotal,
        decimal deposit = 0m)
    {
        var item = await _db.CreateItemAsync(itemCode, "صنف " + itemCode);
        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount, deposit_amount)
            VALUES (@id, @branch, @date, 'confirmed', @customer, @employee,
                    @total, @deposit) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, date,
            customer = seed.CustomerId, employee = seed.EmployeeId,
            total = bookingTotal, deposit
        });
        var lineId = await SqlGuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 1, @item, @unit, @warehouse, @quantity,
                    @revenue, @revenue, 0, @revenue, 'normal', @employee)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse = seed.WarehouseId, quantity,
            revenue, employee = seed.EmployeeId
        });
        var executionId = await SqlGuidAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date, booking_id,
                status, is_reversed)
            VALUES (@id, @branch, @date, @booking, 'posted', false) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, date, booking = bookingId
        });
        await SqlAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                item_id, unit_id, warehouse_id, quantity, meter_units, employee_id,
                unit_price, net_amount, tax_amount, total_amount)
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, @quantity,
                    @meterUnits, @employee, @revenue, @revenue, 0, @revenue)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId, warehouse = seed.WarehouseId,
            quantity, meterUnits, employee = seed.EmployeeId, revenue
        });
        return item.Id;
    }

    private async Task<Guid> RunAsync(DateOnly from, DateOnly to) =>
        await SqlGuidAsync("""
            INSERT INTO payroll_runs (id, status, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'draft', @from, @to, @from, @to) RETURNING id
            """, new { id = Guid.CreateVersion7(), from, to });

    [Fact]
    public async Task Held_uncollected_releases_after_collection_without_double_count()
    {
        var seed = await SeedAsync("P2A");
        var repo = Repo();
        var itemId = await ExecutionAsync(seed, "P2A-IT", new DateOnly(2026, 3, 10),
            quantity: 1m, meterUnits: 0m, revenue: 1000m, bookingTotal: 1000m);
        await repo.SaveRuleAsync(new PayrollCommissionItemRule
        {
            ItemId = itemId, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 50m, EmployeePercent = 20m
        }, null);
        // استثناء الموظف على الصنف: 30٪ بدل العامة 20٪.
        await repo.SaveExceptionAsync(new PayrollCommissionEmployeeException
        {
            EmployeeId = seed.EmployeeId, ItemId = itemId, EmployeePercent = 30m
        }, null);
        await repo.SaveSettingsAsync(new PayrollCommissionSettings
        {
            IsEnabled = true, PayrollItemId = seed.PayrollItemId,
            HoldUncollectedEnabled = true
        }, null);

        var engine = new PayrollCommissionEngine(repo);
        var march = (From: new DateOnly(2026, 3, 1), To: new DateOnly(2026, 3, 31));
        var run1 = await RunAsync(march.From, march.To);
        var held = await engine.CalculateForRunAsync(run1, seed.EmployeeId,
            seed.BranchId, march.From, march.To);
        Assert.Equal(0m, held.Amount);
        Assert.Equal(1, held.HeldUncollectedCount);
        // المحسوب على إجمالي القيمة وبنسبة الاستثناء: 1000×50٪×30٪ = 150.
        Assert.Equal(150m, held.HeldUncollectedAmount);
        var heldList = await repo.ListEntriesAsync(
            PayrollCommissionEntryStatuses.HeldUncollected, seed.BranchId);
        Assert.Contains(heldList, e => e.EmployeeId == seed.EmployeeId
                                       && e.Amount == 150m);

        // دورة أبريل قبل التحصيل: لا شيء — لا يُصرف رصيد فترة سابقة (0299).
        var april = (From: new DateOnly(2026, 4, 1), To: new DateOnly(2026, 4, 30));
        var run2 = await RunAsync(april.From, april.To);
        var nothingYet = await engine.CalculateForRunAsync(run2, seed.EmployeeId,
            seed.BranchId, april.From, april.To);
        Assert.Equal(0m, nothingYet.Amount);
        Assert.Equal(0, nothingYet.IncludedCount);
        var stillHeld = await repo.ListEntriesAsync(
            PayrollCommissionEntryStatuses.HeldUncollected, seed.BranchId);
        Assert.Contains(stillHeld, e => e.EmployeeId == seed.EmployeeId
                                        && e.Amount == 150m);
        // اكتمال التحصيل ثم إعادة حساب **دورة مارس** نفسها: تُفرج كاملة.
        await SqlAsync("UPDATE bookings SET deposit_amount = total_amount " +
                       "WHERE branch_id = @branch", new { branch = seed.BranchId });
        var released = await engine.CalculateForRunAsync(run1, seed.EmployeeId,
            seed.BranchId, march.From, march.To);
        Assert.Equal(150m, released.Amount);
        Assert.Equal(1, released.IncludedCount);

        // إعادة الحساب: المبلغ نفسه بلا ازدواج.
        var recalculated = await engine.CalculateForRunAsync(run1, seed.EmployeeId,
            seed.BranchId, march.From, march.To);
        Assert.Equal(150m, recalculated.Amount);

        // دورة لاحقة بعد الصرف: لا شيء — المحتسبة لا تعود أبداً.
        var may = (From: new DateOnly(2026, 5, 1), To: new DateOnly(2026, 5, 31));
        var run3 = await RunAsync(may.From, may.To);
        var later = await engine.CalculateForRunAsync(run3, seed.EmployeeId,
            seed.BranchId, may.From, may.To);
        Assert.Equal(0m, later.Amount);
        Assert.Equal(0, later.IncludedCount);
    }

    [Fact]
    public async Task Unlisted_item_is_held_then_counted_after_listing_or_excluded()
    {
        var seed = await SeedAsync("P2B");
        var repo = Repo();
        var itemId = await ExecutionAsync(seed, "P2B-IT", new DateOnly(2026, 3, 10),
            quantity: 1m, meterUnits: 100m, revenue: 800m, bookingTotal: 800m,
            deposit: 800m);
        await repo.SaveSettingsAsync(new PayrollCommissionSettings
        {
            IsEnabled = true, PayrollItemId = seed.PayrollItemId,
            HoldUncollectedEnabled = false
        }, null);
        var engine = new PayrollCommissionEngine(repo);
        var march = (From: new DateOnly(2026, 3, 1), To: new DateOnly(2026, 3, 31));
        var run1 = await RunAsync(march.From, march.To);
        var held = await engine.CalculateForRunAsync(run1, seed.EmployeeId,
            seed.BranchId, march.From, march.To);
        Assert.Equal(0m, held.Amount);
        Assert.Equal(1, held.HeldUnlistedCount);
        Assert.Equal(800m, held.HeldUnlistedRevenue);

        // إدراج الصنف بقاعدة نبضات: 100 وحدة عدّاد × 2 = 200 في دورة أبريل.
        await repo.SaveRuleAsync(new PayrollCommissionItemRule
        {
            ItemId = itemId, Method = PayrollCommissionMethods.Quantity,
            QuantityBasis = PayrollCommissionQuantityBases.MeterUnits, UnitValue = 2m
        }, null);
        // أبريل لا تصرف رصيد مارس المعلّق؛ إعادة حساب مارس تحتسبه (0299).
        var april = (From: new DateOnly(2026, 4, 1), To: new DateOnly(2026, 4, 30));
        var run2 = await RunAsync(april.From, april.To);
        var laterRun = await new PayrollCommissionEngine(repo).CalculateForRunAsync(
            run2, seed.EmployeeId, seed.BranchId, april.From, april.To);
        Assert.Equal(0m, laterRun.Amount);
        var counted = await new PayrollCommissionEngine(repo).CalculateForRunAsync(
            run1, seed.EmployeeId, seed.BranchId, march.From, march.To);
        Assert.Equal(200m, counted.Amount);
    }

    [Fact]
    public async Task Disabled_engine_writes_nothing()
    {
        var seed = await SeedAsync("P2C");
        var repo = Repo();
        await ExecutionAsync(seed, "P2C-IT", new DateOnly(2026, 3, 10),
            quantity: 1m, meterUnits: 0m, revenue: 500m, bookingTotal: 500m,
            deposit: 500m);
        await repo.SaveSettingsAsync(new PayrollCommissionSettings
        { IsEnabled = false, PayrollItemId = seed.PayrollItemId }, null);
        var run = await RunAsync(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));
        var result = await new PayrollCommissionEngine(repo).CalculateForRunAsync(
            run, seed.EmployeeId, seed.BranchId,
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));
        Assert.Equal(0m, result.Amount);
        await using var connection = await _db.Factory.OpenAsync();
        var entries = await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM payroll_commission_entries WHERE employee_id = @id",
            new { id = seed.EmployeeId });
        Assert.Equal(0, entries);
    }

    [Fact]
    public async Task Session_fee_disbursement_posts_expense_journal_without_deduction()
    {
        var seed = await SeedAsync("P2D");
        var actor = await _db.AdminActorAsync();
        var repo = Repo();
        var expenseAccount = await SqlGuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, account_type)
            VALUES (@id, 'P2D-EXP', 'مصروف أجر جلسة', '/P2D-EXP/', 'expense')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var treasuryAccount = await SqlGuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, account_type)
            VALUES (@id, 'P2D-CASH', 'خزينة اختبار', '/P2D-CASH/', 'asset_current')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var treasuryId = await SqlGuidAsync("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@id, @branch, 'P2D-T', 'خزينة', 'cash', @account) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, account = treasuryAccount
        });
        var typeId = await repo.SaveExpenseTypeAsync(new PayrollEmployeeExpenseType
        {
            Code = "P2D_SESSION", NameAr = "أجر جلسة", AccountId = expenseAccount,
            IsSessionFee = true
        }, actor.UserId);

        var expense = await repo.CreateEmployeeExpenseAsync(
            new PayrollEmployeeExpenseInput
            {
                BranchId = seed.BranchId, DocDate = new DateOnly(2026, 3, 15),
                EmployeeId = seed.EmployeeId, ExpenseTypeId = typeId,
                TreasuryId = treasuryId, SessionsCount = 4m, UnitAmount = 250m,
                Amount = 1000m
            }, actor.UserId);
        Assert.True(expense.IsSessionFee);
        Assert.NotNull(expense.JournalEntryId);
        await using var connection = await _db.Factory.OpenAsync();
        var status = await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id",
            new { id = expense.JournalEntryId });
        Assert.Equal("posted", status);
        var total = await repo.SessionFeeTotalAsync(seed.EmployeeId,
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));
        Assert.Equal(1000m, total);
        // لا صف سلفة ولا جزاء: أجر الجلسة لا يُخصم من المرتب.
        var advances = await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM employee_advances WHERE employee_id = @id",
            new { id = seed.EmployeeId });
        Assert.Equal(0, advances);
    }
}
