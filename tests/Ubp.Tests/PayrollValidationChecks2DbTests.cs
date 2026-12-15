using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحققات 0304 الأربعة عشر على قاعدة حقيقية: بذور معطّلة، وكل تحقق
/// ينتج نتيجة بالدليل ورسالة عربية وإنجليزية واضحة عند تفعيله من
/// القاعدة، وملاحظات الدورة تُحفظ بالنصين وتُعرض بلغة الواجهة.
/// </summary>
public sealed partial class PayrollValidationChecks2DbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollValidationChecks2DbTests(TestDb db) => _db = db;
    private PayrollValidationRepository Repo() => new(_db.Factory);

    private PayrollValidationService Service() => new(Repo(),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))));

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

    private sealed record Seed(Guid BranchId, Guid EmployeeId, Guid CustomerId,
        Guid WarehouseId);

    private async Task<Seed> SeedAsync(string code, string nameAr = "موظف تحقق",
        bool executor = true)
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync(code, $"فرع {code}");
        var warehouse = await _db.CreateWarehouseAsync(code + "-W", $"مخزن {code}", branch);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code + "-1", NameAr = nameAr + " " + code, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        if (executor)
            await SqlAsync("UPDATE employees SET is_service_executor = true WHERE id = @id",
                new { id = employeeId });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = code + "-C", NameAr = $"عميل {code}" });
        return new Seed(branch, employeeId, customer.Id, warehouse);
    }

    private static PayrollRun Run(Guid branchId, int month = 3) => new()
    {
        Id = Guid.CreateVersion7(), BranchId = branchId,
        SalaryFrom = new DateOnly(2026, month, 1),
        SalaryTo = new DateOnly(2026, month, DateTime.DaysInMonth(2026, month)),
        VariablesFrom = new DateOnly(2026, month, 1),
        VariablesTo = new DateOnly(2026, month, DateTime.DaysInMonth(2026, month))
    };

    private async Task InsertRunAsync(PayrollRun run, string status = "calculated")
    {
        await SqlAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to, run_type)
            VALUES (@id, @status, @branch, @from, @to, @from, @to, 'REGULAR')
            """, new
        {
            id = run.Id, status, branch = run.BranchId,
            from = run.SalaryFrom, to = run.SalaryTo
        });
    }

    private async Task<Guid> InsertResultAsync(Guid runId, Guid employeeId,
        decimal gross, decimal deductions, decimal net)
    {
        return await SqlGuidAsync("""
            INSERT INTO payroll_results (id, payroll_run_id, employee_id,
                currency_code, gross_amount, deductions_amount, net_amount,
                calculation_version)
            VALUES (@id, @run, @employee, 'EGP', @gross, @deductions, @net, 'test')
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), run = runId, employee = employeeId,
            gross, deductions, net
        });
    }

    private async Task EnableAsync(string checkCode, decimal? threshold = null,
        decimal? threshold2 = null,
        string appliesTo = PayrollCheckAppliesTo.AllActive)
    {
        var actor = await _db.AdminActorAsync();
        var rule = (await Repo().ListRulesAsync()).Single(r => r.CheckCode == checkCode);
        rule.IsEnabled = true;
        if (threshold is not null) rule.ThresholdValue = threshold;
        if (threshold2 is not null) rule.ThresholdValue2 = threshold2;
        rule.AppliesTo = appliesTo;
        await Service().SaveRuleAsync(rule, actor);
    }

    private async Task DisableAllAsync() =>
        await SqlAsync("UPDATE payroll_check_rules SET is_enabled = false", new { });

    private async Task<(Guid BookingId, Guid LineId, Guid ItemId)> ExecutionAsync(
        Seed seed, string itemCode, DateOnly date, decimal revenue,
        Guid? categoryId = null)
    {
        var item = await _db.CreateItemAsync(itemCode, "صنف " + itemCode);
        if (categoryId is not null)
            await SqlAsync("UPDATE items SET category_id = @category WHERE id = @id",
                new { category = categoryId, id = item.Id });
        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount, deposit_amount, doc_no)
            VALUES (@id, @branch, @date, 'confirmed', @customer, @employee,
                    @revenue, 0, @docNo)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, date,
            customer = seed.CustomerId, employee = seed.EmployeeId, revenue,
            docNo = itemCode + "-B"
        });
        var bookingLineId = await SqlGuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                    @revenue, @revenue, 0, @revenue, 'normal', @employee)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse = seed.WarehouseId,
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
        var lineId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                item_id, unit_id, warehouse_id, quantity, meter_units, employee_id,
                unit_price, net_amount, tax_amount, total_amount)
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1, 0, @employee,
                    @revenue, @revenue, 0, @revenue)
            """, new
        {
            id = lineId, execution = executionId, line = bookingLineId,
            item = item.Id, unit = item.BaseUnitId, warehouse = seed.WarehouseId,
            employee = seed.EmployeeId, revenue
        });
        return (bookingId, lineId, item.Id);
    }

    [Fact]
    public async Task New_seeds_are_disabled_with_editable_defaults()
    {
        var rules = await Repo().ListRulesAsync();
        Assert.Equal(23, rules.Count);
        Assert.All(rules, r => Assert.False(r.IsEnabled));
        var abnormal = rules.Single(r =>
            r.CheckCode == PayrollCheckCodes.AbnormalDayHours);
        Assert.Equal(13m, abnormal.ThresholdValue);
        await using var connection = await _db.Factory.OpenAsync();
        var hasMessageEn = await connection.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM information_schema.columns
                WHERE table_name = 'payroll_run_issues'
                  AND column_name = 'message_en')
            """);
        Assert.True(hasMessageEn);
    }

    [Fact]
    public async Task Net_change_zero_pay_abnormal_hours_and_mismatch()
    {
        try
        {
            var seed = await SeedAsync("V2A");
            var previous = Run(seed.BranchId, 2);
            previous.SalaryTo = new DateOnly(2026, 2, 28);
            previous.VariablesTo = previous.SalaryTo;
            var current = Run(seed.BranchId, 3);
            await InsertRunAsync(previous, "approved");
            await InsertRunAsync(current);
            await InsertResultAsync(previous.Id, seed.EmployeeId, 1000, 0, 1000);
            var resultId = await InsertResultAsync(
                current.Id, seed.EmployeeId, 2000, 0, 2000);
            // بنود استحقاق 1500 فقط مقابل إجمالي 2000: فرق مطابقات.
            await SqlAsync("""
                INSERT INTO payroll_items (id, code, name_ar, category_code)
                VALUES (@id, 'V2A_EARN', 'استحقاق تجريبي', 'earning')
                ON CONFLICT (code) DO NOTHING
                """, new { id = Guid.CreateVersion7() });
            await SqlAsync("""
                INSERT INTO payroll_result_details
                    (id, payroll_result_id, item_code, amount)
                VALUES (@id, @result, 'V2A_EARN', 1500)
                """, new { id = Guid.CreateVersion7(), result = resultId });
            // يوم 15 ساعة + حضور لموظف ثانٍ نتيجته صفر.
            var zeroId = Guid.CreateVersion7();
            var actor = await _db.AdminActorAsync();
            await _db.EmployeeRepo.CreateAsync(zeroId, new EmployeeInput
            {
                Code = "V2A-2", NameAr = "موظف صفر V2A", BranchId = seed.BranchId,
                HireDate = new DateTime(2025, 1, 1), IsActive = true
            }, actor.UserId);
            await InsertResultAsync(current.Id, zeroId, 0, 0, 0);
            await SqlAsync("""
                INSERT INTO attendance_daily (id, employee_id, work_date,
                    worked_hours, check_in, check_out, status)
                VALUES (@id, @employee, '2026-03-05', 15, '08:00', '23:00', 'processed'),
                       (@id2, @zero, '2026-03-06', 8, '09:00', '17:00', 'processed')
                """, new
            {
                id = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                employee = seed.EmployeeId, zero = zeroId
            });

            await EnableAsync(PayrollCheckCodes.NetChangeVsPrevious, 25m, 0m);
            await EnableAsync(PayrollCheckCodes.ZeroPayWithActivity);
            await EnableAsync(PayrollCheckCodes.AbnormalDayHours, 13m);
            await EnableAsync(PayrollCheckCodes.ResultLinesTotalMismatch, 0.01m);
            var findings = await Service().RunPreApprovalChecksAsync(current);

            var net = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.NetChangeVsPrevious);
            Assert.Contains("زاد من 1,000.00", net.Message);
            Assert.Contains("increased from 1,000.00", net.MessageEn);
            Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.ZeroPayWithActivity
                && f.EmployeeId == zeroId);
            var hours = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.AbnormalDayHours);
            Assert.Contains("15 ساعة", hours.Message);
            Assert.Contains("05/03/2026", hours.Message);
            var mismatch = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.ResultLinesTotalMismatch);
            Assert.Contains("1,500.00", mismatch.Message);
            Assert.All(findings, f =>
            {
                Assert.False(string.IsNullOrWhiteSpace(f.MessageEn));
                Assert.DoesNotContain("VAL_", f.Message);
            });
        }
        finally { await DisableAllAsync(); }
    }
}
