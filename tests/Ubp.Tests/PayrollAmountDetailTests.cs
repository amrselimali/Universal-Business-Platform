using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تفصيل أرقام كشف المرتبات بأسطر مصدرها: توزيع الإضافي/الغياب على
/// الأيام بمجموع مطابق تماماً، وأسطر يوم حضور وعمليات عمولة من قاعدة
/// حقيقية بسعر ساعة وتواريخ وحساب لكل عملية.
/// </summary>
public sealed class PayrollAmountDetailTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollAmountDetailTests(TestDb db) => _db = db;

    private PayrollAmountDetailService Service() => new(
        _db.Factory, new PayrollConfigurationRepository(_db.Factory));

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<Guid> SqlGuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    private async Task SeedBasisAsync(Guid employeeId, string code)
    {
        var itemId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, @code, 'راتب أساسي', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7(), code });
        await SqlAsync("""
            INSERT INTO payroll_employee_items (id, employee_id, payroll_item_id,
                is_active, amount)
            VALUES (@id, @employee, @item, true, 6200)
            """, new { id = Guid.CreateVersion7(), employee = employeeId, item = itemId });
    }

    [Fact]
    public async Task Overtime_detail_lists_each_day_and_sums_to_amount()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("AD-OT", "فرع تفصيل الإضافي");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "AD-OT-1", NameAr = "موظف الإضافي", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await SeedBasisAsync(employeeId, "AD_OT_BASIC");
        var runId = await SqlGuidAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                '2026-11-24', '2026-12-23') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        await SqlAsync("""
            INSERT INTO attendance_daily (id, employee_id, work_date, worked_hours,
                overtime_hours, absence_hours, check_in, check_out, status)
            VALUES (@id1, @employee, '2026-12-02', 10, 2, 0, '08:00', '18:00', 'approved'),
                   (@id2, @employee, '2026-12-03', 9, 1, 0, '08:00', '17:00', 'approved')
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
            employee = employeeId
        });

        var lines = await Service().ListSourceLinesAsync(
            runId, employeeId, "OVERTIME", 75m);

        Assert.Equal(3, lines.Count); // سعر الساعة + يومان
        Assert.Equal(75m, lines.Where(l => !l.IsInfo).Sum(l => l.Amount));
        Assert.Equal(new DateOnly(2026, 12, 2), lines[1].Date);
        Assert.Contains("25.0000", lines[0].TitleAr);
        Assert.Contains("08:00", lines[1].InfoAr);
        Assert.Contains("18:00", lines[1].InfoAr);
        Assert.Contains("سعر الساعة", lines[1].InfoAr);
        Assert.Equal(50m, lines[1].Amount);
        Assert.Equal(25m, lines[2].Amount);
    }

    [Fact]
    public async Task Absence_detail_lists_missing_days_at_real_rate()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("AD-AB", "فرع تفصيل الغياب");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "AD-AB-1", NameAr = "موظف الغياب", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await SeedBasisAsync(employeeId, "AD_AB_BASIC");
        var runId = await SqlGuidAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                '2026-12-01', '2026-12-03') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        await SqlAsync("""
            INSERT INTO attendance_daily (id, employee_id, work_date, worked_hours,
                overtime_hours, absence_hours, check_in, check_out, status)
            VALUES (@id, @employee, '2026-12-01', 6, 0, 2, '10:06', '18:10', 'approved')
            """, new { id = Guid.CreateVersion7(), employee = employeeId });
        await SqlAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'ABSENCE_DEDUCTION', 'خصم الغياب', 'deduction')
            ON CONFLICT DO NOTHING
            """, new { id = Guid.CreateVersion7() });
        await SqlAsync("""
            INSERT INTO payroll_item_policies (id, payroll_item_id, method, parameters,
                effective_from, missing_day_as_absence, exclude_weekends,
                exclude_approved_leaves)
            SELECT @id, id, 'absence', '{}'::jsonb, '2000-01-01', true, true, true
            FROM payroll_items WHERE code = 'ABSENCE_DEDUCTION'
            ON CONFLICT (payroll_item_id, effective_from) DO UPDATE SET
                missing_day_as_absence = true, exclude_weekends = true,
                exclude_approved_leaves = true
            """, new { id = Guid.CreateVersion7() });
        try
        {
            var lines = await Service().ListSourceLinesAsync(
                runId, employeeId, "ABSENCE_DEDUCTION", 450m);
            Assert.Equal(450m, lines.Where(l => !l.IsInfo).Sum(l => l.Amount));
            Assert.Contains(lines, l => l.TitleAr.Contains("سعر الساعة 25"));
            Assert.Equal(2, lines.Count(l => l.TitleAr == "يوم بلا صف حضور"));
            Assert.Contains(lines, l => l.Date == new DateOnly(2026, 12, 1)
                && l.Amount == 50m);
        }
        finally
        {
            await SqlAsync("""
                UPDATE payroll_item_policies SET missing_day_as_absence = false
                WHERE payroll_item_id IN
                    (SELECT id FROM payroll_items WHERE code = 'ABSENCE_DEDUCTION')
                """, new { });
        }
    }

    [Fact]
    public async Task Commission_detail_lists_each_operation_and_sums_to_amount()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("AD-CM", "فرع تفصيل العمولة");
        var warehouse = await _db.CreateWarehouseAsync("AD-CM-W", "مخزن العمولة", branch);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "AD-CM-1", NameAr = "موظف العمولة", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "AD-CM-C", NameAr = "عميل العمولة" });
        var payrollItemId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'AD_CM_COMM', 'عمولة', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        await SqlAsync("""
            INSERT INTO payroll_commission_settings (id, is_enabled, payroll_item_id)
            VALUES (1, true, @item)
            ON CONFLICT (id) DO UPDATE SET is_enabled = true,
                payroll_item_id = EXCLUDED.payroll_item_id
            """, new { item = payrollItemId });
        var runId = await SqlGuidAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                '2026-11-24', '2026-12-23') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });

        async Task EntryAsync(string itemCode, DateOnly date, decimal revenue,
            decimal amount, string status)
        {
            var item = await _db.CreateItemAsync(itemCode, "صنف " + itemCode);
            var bookingId = await SqlGuidAsync("""
                INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                    assigned_employee_id, total_amount, deposit_amount, settled_amount)
                VALUES (@id, @branch, @date, 'confirmed', @customer, @employee,
                        @revenue, @revenue, 0) RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch, date, customer = customer.Id,
                employee = employeeId, revenue
            });
            var lineId = await SqlGuidAsync("""
                INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                    warehouse_id, quantity, unit_price, net_amount, tax_amount,
                    total_amount, operation_type, employee_id)
                VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                        @revenue, @revenue, 0, @revenue, 'normal', @employee)
                RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
                unit = item.BaseUnitId, warehouse, revenue, employee = employeeId
            });
            var executionId = await SqlGuidAsync("""
                INSERT INTO booking_executions (id, branch_id, execution_date,
                    booking_id, status, is_reversed)
                VALUES (@id, @branch, @date, @booking, 'posted', false) RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch, date, booking = bookingId
            });
            var executionLineId = await SqlGuidAsync("""
                INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                    item_id, unit_id, warehouse_id, quantity, meter_units, employee_id,
                    unit_price, net_amount, tax_amount, total_amount)
                VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1, 0,
                        @employee, @revenue, @revenue, 0, @revenue) RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), execution = executionId, line = lineId,
                item = item.Id, unit = item.BaseUnitId, warehouse,
                employee = employeeId, revenue
            });
            await SqlAsync("""
                INSERT INTO payroll_commission_entries (id, execution_line_id,
                    employee_id, item_id, booking_id, branch_id, execution_date,
                    quantity, revenue, method, profit_percent, employee_percent,
                    amount, status, payroll_run_id, rule_scope)
                VALUES (@id, @executionLine, @employee, @item, @booking, @branch,
                    @date, 1, @revenue, 'revenue', 100, 10, @amount, @status,
                    @run, 'item')
                """, new
            {
                id = Guid.CreateVersion7(), executionLine = executionLineId,
                employee = employeeId, item = item.Id, booking = bookingId,
                branch, date, revenue, amount, status,
                run = status == "included" ? runId : (Guid?)null
            });
        }

        await EntryAsync("AD-CM-I1", new DateOnly(2026, 12, 2), 1000m, 100m, "included");
        await EntryAsync("AD-CM-I2", new DateOnly(2026, 12, 5), 500m, 50m, "included");
        await EntryAsync("AD-CM-I3", new DateOnly(2026, 12, 7), 300m, 30m,
            "held_uncollected");

        var lines = await Service().ListSourceLinesAsync(
            runId, employeeId, "AD_CM_COMM", 150m);

        Assert.Equal(3, lines.Count);
        Assert.Equal(150m, lines.Where(l => !l.IsInfo).Sum(l => l.Amount));
        Assert.Equal(new DateOnly(2026, 12, 2), lines[0].Date);
        Assert.Contains("إيراد 1000", lines[0].InfoAr);
        Assert.Contains("موظف 10%", lines[0].InfoAr);
        Assert.Contains("التحصيل مكتمل", lines[0].InfoAr);
        Assert.True(lines[2].IsInfo);
        Assert.Contains("معلّقة", lines[2].InfoAr);
    }
}
