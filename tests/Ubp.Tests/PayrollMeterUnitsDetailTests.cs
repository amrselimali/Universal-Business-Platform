using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تفصيل بند معادلة وحدات العدّاد (عمولة البلصات): سطر لكل عملية تنفيذ
/// بعدد وحداتها وقيمة الوحدة وقيمتها، بمجموع مطابق — لا شرح عام.
/// </summary>
public sealed class PayrollMeterUnitsDetailTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollMeterUnitsDetailTests(TestDb db) => _db = db;

    [Fact]
    public async Task Meter_units_detail_lists_each_operation_and_sums_to_amount()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("AD-MU", "فرع تفصيل البلصات");
        var warehouse = await _db.CreateWarehouseAsync("AD-MU-W", "مخزن البلصات", branch);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "AD-MU-1", NameAr = "موظفة البلصات", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "AD-MU-C", NameAr = "عميلة البلصات" });
        var item = await _db.CreateItemAsync("AD-MU-LASER", "ليزر");

        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_formulas (code, name_ar, expression)
            VALUES ('AD_MU_PULSE_F', 'عمولة بلصات', 'METER_UNITS_TOTAL * 0.03')
            ON CONFLICT (code) DO UPDATE SET expression = EXCLUDED.expression
            """);
        var payrollItemId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'AD_MU_PULSE', 'عمولة بلصات ليزر', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var runId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                '2026-11-24', '2026-12-23') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        var resultId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_results (id, payroll_run_id, employee_id,
                currency_code, gross_amount, deductions_amount, net_amount,
                calculation_version)
            VALUES (@id, @run, @employee, 'EGP', 912.57, 0, 912.57, 'test')
            RETURNING id
            """, new { id = Guid.CreateVersion7(), run = runId, employee = employeeId });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_result_details (id, payroll_result_id, item_code,
                amount, formula_reference)
            VALUES (@id, @result, 'AD_MU_PULSE', 912.57, 'AD_MU_PULSE_F')
            """, new { id = Guid.CreateVersion7(), result = resultId });
        _ = payrollItemId;

        async Task ExecutionAsync(DateOnly date, decimal units, string status)
        {
            var bookingId = await connection.ExecuteScalarAsync<Guid>("""
                INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                    assigned_employee_id, total_amount, deposit_amount, settled_amount)
                VALUES (@id, @branch, @date, 'confirmed', @customer, @employee,
                        1000, 1000, 0) RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch, date, customer = customer.Id,
                employee = employeeId
            });
            var lineId = await connection.ExecuteScalarAsync<Guid>("""
                INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                    warehouse_id, quantity, unit_price, net_amount, tax_amount,
                    total_amount, operation_type, employee_id)
                VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                        1000, 1000, 0, 1000, 'normal', @employee)
                RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
                unit = item.BaseUnitId, warehouse, employee = employeeId
            });
            var executionId = await connection.ExecuteScalarAsync<Guid>("""
                INSERT INTO booking_executions (id, branch_id, execution_date,
                    booking_id, status, is_reversed)
                VALUES (@id, @branch, @date, @booking, @status, false) RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch, date, booking = bookingId, status
            });
            await connection.ExecuteAsync("""
                INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                    item_id, unit_id, warehouse_id, quantity, meter_units, employee_id,
                    unit_price, net_amount, tax_amount, total_amount)
                VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1, @units,
                        @employee, 1000, 1000, 0, 1000)
                """, new
            {
                id = Guid.CreateVersion7(), execution = executionId, line = lineId,
                item = item.Id, unit = item.BaseUnitId, warehouse, units,
                employee = employeeId
            });
        }

        // 30419 وحدة مرحَّلة = 912.57؛ المسودة والخارجة عن الفترة لا تدخلان.
        await ExecutionAsync(new DateOnly(2026, 11, 26), 20000m, "posted");
        await ExecutionAsync(new DateOnly(2026, 12, 2), 10419m, "posted");
        await ExecutionAsync(new DateOnly(2026, 12, 3), 5000m, "draft");
        await ExecutionAsync(new DateOnly(2026, 11, 20), 7000m, "posted");

        var service = new PayrollAmountDetailService(
            _db.Factory, new PayrollConfigurationRepository(_db.Factory));
        var lines = await service.ListSourceLinesAsync(
            runId, employeeId, "AD_MU_PULSE", 912.57m);

        Assert.Equal(3, lines.Count); // قيمة الوحدة + عمليتان
        Assert.Equal(912.57m, lines.Where(l => !l.IsInfo).Sum(l => l.Amount));
        Assert.Contains("قيمة الوحدة 0.0300", lines[0].TitleAr);
        Assert.Contains("إجمالي الوحدات 30419", lines[0].TitleAr);
        Assert.Equal(new DateOnly(2026, 11, 26), lines[1].Date);
        Assert.Contains("عدد الوحدات 20000", lines[1].InfoAr);
        Assert.Contains("قيمة الوحدة", lines[1].InfoAr);
        Assert.Equal(600m, lines[1].Amount);
        Assert.Equal(312.57m, lines[2].Amount);
        Assert.DoesNotContain(lines, l => l.InfoAr.Contains("مدخل حساب كما خُزن"));
    }
}
