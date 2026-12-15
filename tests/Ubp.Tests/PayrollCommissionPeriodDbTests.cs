using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0299 — نطاق الدورة: المحرك لا يلمس أي سطر تنفيذ قبل بداية فترة المتغيرات،
/// فلا يُصرف رصيد معلّق من فترة سابقة داخل دورة لاحقة، والمعلّق داخل الفترة
/// يبقى مرشحاً ويتحرر عند تحقق شرطه.
/// </summary>
public sealed class PayrollCommissionPeriodDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCommissionPeriodDbTests(TestDb db) => _db = db;

    private async Task<Guid> GuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    private async Task RunAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    /// <summary>فرع وموظف وبند مرتبات للعمولة وعميل ومخزن — أقل بيانات لازمة.</summary>
    private async Task<(Guid BranchId, Guid EmployeeId, Guid CustomerId,
        Guid WarehouseId, Guid PayrollItemId)> SeedAsync(string code)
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
        var payrollItemId = await GuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'عمولة تنفيذ', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code = code + "_COMM" });
        return (branch, employeeId, customer.Id, warehouse, payrollItemId);
    }

    private async Task<Guid> ExecutionAsync(Guid branch, Guid employee, Guid customer,
        Guid warehouse, string itemCode, DateOnly date, decimal meterUnits,
        decimal revenue)
    {
        var item = await _db.CreateItemAsync(itemCode, "صنف " + itemCode);
        var bookingId = await GuidAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount, deposit_amount)
            VALUES (@id, @branch, @date, 'confirmed', @customer, @employee,
                    @revenue, @revenue) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch, date, customer, employee, revenue
        });
        var lineId = await GuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                    @revenue, @revenue, 0, @revenue, 'normal', @employee) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse, revenue, employee
        });
        var executionId = await GuidAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date, booking_id,
                status, is_reversed)
            VALUES (@id, @branch, @date, @booking, 'posted', false) RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, date, booking = bookingId });
        await RunAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                item_id, unit_id, warehouse_id, quantity, meter_units, employee_id,
                unit_price, net_amount, tax_amount, total_amount)
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1,
                    @meterUnits, @employee, @revenue, @revenue, 0, @revenue)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId, warehouse, meterUnits,
            employee, revenue
        });
        return item.Id;
    }

    [Fact]
    public async Task Execution_before_the_run_period_is_never_touched()
    {
        var seed = await SeedAsync("P3A");
        var repo = new PayrollCommissionRepository(_db.Factory);
        // سطر قبل الفترة بـ 500 وحدة، وسطر داخلها بـ 10 وحدات، بقيمة وحدة 2.
        var oldItemId = await ExecutionAsync(seed.BranchId, seed.EmployeeId,
            seed.CustomerId, seed.WarehouseId, "P3A-OLD", new DateOnly(2026, 2, 20),
            meterUnits: 500m, revenue: 500m);
        await ExecutionAsync(seed.BranchId, seed.EmployeeId, seed.CustomerId,
            seed.WarehouseId, "P3A-NEW", new DateOnly(2026, 3, 10),
            meterUnits: 10m, revenue: 100m);
        await repo.SaveRuleAsync(new PayrollCommissionItemRule
        {
            ItemId = oldItemId, Method = PayrollCommissionMethods.Quantity,
            QuantityBasis = PayrollCommissionQuantityBases.MeterUnits, UnitValue = 2m
        }, null);
        await repo.SaveSettingsAsync(new PayrollCommissionSettings
        {
            IsEnabled = true, PayrollItemId = seed.PayrollItemId,
            HoldUncollectedEnabled = false
        }, null);
        var runId = await GuidAsync("""
            INSERT INTO payroll_runs (id, status, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'draft', DATE '2026-03-01', DATE '2026-03-31',
                    DATE '2026-03-01', DATE '2026-03-31') RETURNING id
            """, new { id = Guid.CreateVersion7() });

        var result = await new PayrollCommissionEngine(repo).CalculateForRunAsync(
            runId, seed.EmployeeId, seed.BranchId,
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));

        // سطر فبراير خارج النطاق تماماً: لا عمولة ولا قيد دفتر.
        await using var connection = await _db.Factory.OpenAsync();
        var february = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM payroll_commission_entries
            WHERE employee_id = @id AND execution_date < DATE '2026-03-01'
            """, new { id = seed.EmployeeId });
        Assert.Equal(0, february);
        Assert.Equal(0m, result.Amount);
        Assert.Equal(0, result.IncludedCount);
        // داخل الفترة وليس على الصنف ذي القاعدة: معلّق لصنف بلا قاعدة، لا مبلغ.
        Assert.Equal(1, result.HeldUnlistedCount);
    }
}
