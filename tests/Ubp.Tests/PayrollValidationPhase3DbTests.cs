using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 3 — التحقق والمخرجات (0288) على قاعدة حقيقية: بذور معطّلة،
/// فحوصات قبل الاعتماد بالدليل (تنفيذ بلا إيراد، حضور/تنفيذ متقاطعان،
/// سعر وحدة بنطاق صنف يتغلب على العام، خصومات مشتبه فيها)، بوابات قبل
/// الحساب (بصمة ناقصة/عمولة معلّقة/بيانات ناقصة) بحدّ مسموح، حفظ
/// التجاوز الموثق عند إعادة التوليد، قسيمة بالأسماء مع تجميع بنود
/// الحضور، صف إجماليات السجل، وخطة سداد لا تتجاوز الصافي.
/// </summary>
public sealed partial class PayrollValidationPhase3DbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollValidationPhase3DbTests(TestDb db) => _db = db;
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

    private async Task<Seed> SeedAsync(string code, bool executor = true)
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
        if (executor)
            await SqlAsync("UPDATE employees SET is_service_executor = true WHERE id = @id",
                new { id = employeeId });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = code + "-C", NameAr = $"عميل {code}" });
        return new Seed(branch, employeeId, customer.Id, warehouse);
    }

    private async Task<Guid> ExecutionAsync(Seed seed, string itemCode, DateOnly date,
        decimal unitPrice, decimal revenue)
    {
        var item = await _db.CreateItemAsync(itemCode, "صنف " + itemCode);
        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount, deposit_amount)
            VALUES (@id, @branch, @date, 'confirmed', @customer, @employee, @revenue, 0)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, date,
            customer = seed.CustomerId, employee = seed.EmployeeId, revenue
        });
        var lineId = await SqlGuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                    @unitPrice, @revenue, 0, @revenue, 'normal', @employee)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse = seed.WarehouseId,
            unitPrice, revenue, employee = seed.EmployeeId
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
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1, 0, @employee,
                    @unitPrice, @revenue, 0, @revenue)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId, warehouse = seed.WarehouseId,
            employee = seed.EmployeeId, unitPrice, revenue
        });
        return item.Id;
    }

    private static PayrollRun Run(Guid branchId) => new()
    {
        Id = Guid.CreateVersion7(), BranchId = branchId,
        SalaryFrom = new DateOnly(2026, 3, 1), SalaryTo = new DateOnly(2026, 3, 31),
        VariablesFrom = new DateOnly(2026, 3, 1), VariablesTo = new DateOnly(2026, 3, 31)
    };

    private async Task EnableAsync(string checkCode, string severity = "warning",
        decimal? threshold = null, decimal? threshold2 = null,
        string appliesTo = PayrollCheckAppliesTo.Executors)
    {
        var actor = await _db.AdminActorAsync();
        var rule = (await Repo().ListRulesAsync()).Single(r => r.CheckCode == checkCode);
        rule.IsEnabled = true;
        rule.Severity = severity;
        if (threshold is not null) rule.ThresholdValue = threshold;
        if (threshold2 is not null) rule.ThresholdValue2 = threshold2;
        rule.AppliesTo = appliesTo;
        await Service().SaveRuleAsync(rule, actor);
    }

    private async Task DisableAllAsync() =>
        await SqlAsync("UPDATE payroll_check_rules SET is_enabled = false", new { });

    [Fact]
    public async Task Seeds_are_disabled_and_outputs_have_editable_defaults()
    {
        var rules = await Repo().ListRulesAsync();
        // 29 قاعدة: الـ28 السابقة + القاعدة التي أضافتها 0307_payroll_executed_quantity_category_check.sql
        // (commit b6810e5، 2026-12-16) وهي executed_quantity_category_over_limit — البذور في
        // 0288/0304/0305/0307، ولا ميجريشن أخرى تضيف قاعدة فحص بعدها.
        Assert.Equal(29, rules.Count);
        Assert.All(rules, r => Assert.False(r.IsEnabled));
        var denominations = await Repo().ListDenominationsAsync();
        Assert.Contains(denominations, d => d.Value == 200m && d.IsEnabled);
        var settings = await Repo().GetOutputSettingsAsync();
        Assert.True(settings.ShowRegisterTotals);
        Assert.False(settings.GroupAttendanceItems);
        Assert.Null(settings.TransferFeeAccountId);
        // بلا تفعيل لا نتائج إطلاقاً — السلوك القائم لا يتغير.
        var seed = await SeedAsync("P3A");
        Assert.Empty(await Service().RunPreApprovalChecksAsync(Run(seed.BranchId)));
        Assert.Empty(await Service().RunPreCalculationGatesAsync(Run(seed.BranchId)));
    }

    [Fact]
    public async Task Pre_approval_checks_report_evidence_and_item_range_wins()
    {
        try
        {
            var seed = await SeedAsync("P3B");
            var date = new DateOnly(2026, 3, 10);
            // تنفيذ بلا إيراد وبسعر وحدة 10.
            var itemId = await ExecutionAsync(seed, "P3B-IT", date, 10m, 0m);
            await EnableAsync(PayrollCheckCodes.ExecutionWithoutRevenue,
                PayrollIssueSeverities.Blocking, threshold: 0m);
            await EnableAsync(PayrollCheckCodes.ExecutionWithoutAttendance,
                threshold: 1m, threshold2: 0m);
            // نطاق عام 50-500 يجعل 10 خارجاً، لكن نطاق الصنف 5-15 يغطيه.
            await EnableAsync(PayrollCheckCodes.UnitPriceOutOfRange,
                threshold: 50m, threshold2: 500m);
            var actor = await _db.AdminActorAsync();
            await Service().SavePriceRangeAsync(new PayrollItemPriceRange
            {
                ItemId = itemId, MinPrice = 5m, MaxPrice = 15m, IsEnabled = true
            }, actor);

            var findings = await Service().RunPreApprovalChecksAsync(Run(seed.BranchId));
            Assert.Contains(findings, f =>
                f.CheckCode == PayrollCheckCodes.ExecutionWithoutRevenue
                && f.Severity == PayrollIssueSeverities.Blocking
                && f.EmployeeId == seed.EmployeeId);
            Assert.Contains(findings, f =>
                f.CheckCode == PayrollCheckCodes.ExecutionWithoutAttendance);
            Assert.DoesNotContain(findings, f =>
                f.CheckCode == PayrollCheckCodes.UnitPriceOutOfRange);

            // تعطيل نطاق الصنف يعيد العمل بالنطاق العام فيظهر السعر خارجاً.
            await Service().SavePriceRangeAsync(new PayrollItemPriceRange
            {
                ItemId = itemId, MinPrice = 5m, MaxPrice = 15m, IsEnabled = false
            }, actor);
            findings = await Service().RunPreApprovalChecksAsync(Run(seed.BranchId));
            Assert.Contains(findings, f =>
                f.CheckCode == PayrollCheckCodes.UnitPriceOutOfRange);
        }
        finally { await DisableAllAsync(); }
    }

    [Fact]
    public async Task Attendance_without_execution_and_gates_with_allowance()
    {
        try
        {
            var seed = await SeedAsync("P3C");
            await SqlAsync("""
                INSERT INTO attendance_daily (id, employee_id, work_date,
                    worked_hours, check_in, check_out, status)
                VALUES (@id, @employee, '2026-03-05', 8, '09:00', '17:00', 'processed'),
                       (@id2, @employee, '2026-03-06', 0, '09:00', NULL, 'raw')
                """, new
            {
                id = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                employee = seed.EmployeeId
            });
            await EnableAsync(PayrollCheckCodes.AttendanceWithoutExecution, threshold: 1m);
            var findings = await Service().RunPreApprovalChecksAsync(Run(seed.BranchId));
            Assert.Contains(findings, f =>
                f.CheckCode == PayrollCheckCodes.AttendanceWithoutExecution
                && f.EmployeeId == seed.EmployeeId);

            // بوابة البصمة الناقصة: حد مسموح 1 يمرّر بصمة واحدة، و0 يمنع.
            await EnableAsync(PayrollCheckCodes.GateIncompletePunches,
                PayrollIssueSeverities.Blocking, threshold: 1m,
                appliesTo: PayrollCheckAppliesTo.AllActive);
            Assert.DoesNotContain(
                await Service().RunPreCalculationGatesAsync(Run(seed.BranchId)),
                f => f.CheckCode == PayrollCheckCodes.GateIncompletePunches);
            await EnableAsync(PayrollCheckCodes.GateIncompletePunches,
                PayrollIssueSeverities.Blocking, threshold: 0m,
                appliesTo: PayrollCheckAppliesTo.AllActive);
            // بوابة البيانات الناقصة: الموظف بلا ملف مرتبات.
            await EnableAsync(PayrollCheckCodes.GateMissingEmployeeData,
                threshold: 0m, appliesTo: PayrollCheckAppliesTo.AllActive);
            var gates = await Service().RunPreCalculationGatesAsync(Run(seed.BranchId));
            Assert.Contains(gates, f =>
                f.CheckCode == PayrollCheckCodes.GateIncompletePunches
                && f.Severity == PayrollIssueSeverities.Blocking);
            Assert.Contains(gates, f =>
                f.CheckCode == PayrollCheckCodes.GateMissingEmployeeData
                && f.EmployeeId == seed.EmployeeId);
        }
        finally { await DisableAllAsync(); }
    }

    [Fact]
    public async Task Suspect_deductions_evidence_and_override_survives_regeneration()
    {
        try
        {
            var seed = await SeedAsync("P3D");
            var run = Run(seed.BranchId);
            await SqlAsync("""
                INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                    variables_from, variables_to)
                VALUES (@id, 'calculated', @branch, @from, @to, @from, @to)
                """, new
            {
                id = run.Id, branch = seed.BranchId,
                from = run.SalaryFrom, to = run.SalaryTo
            });
            var itemId = await SqlGuidAsync("""
                INSERT INTO payroll_items (id, code, name_ar, category_code)
                VALUES (@id, 'P3D_DED', 'خصم تجريبي', 'deduction') RETURNING id
                """, new { id = Guid.CreateVersion7() });
            var resultId = await SqlGuidAsync("""
                INSERT INTO payroll_results (id, payroll_run_id, employee_id,
                    currency_code, gross_amount, deductions_amount, net_amount,
                    calculation_version)
                VALUES (@id, @run, @employee, 'EGP', 1000, 700, 300, 'test')
                RETURNING id
                """, new { id = Guid.CreateVersion7(), run = run.Id, employee = seed.EmployeeId });
            await SqlAsync("""
                INSERT INTO payroll_result_details (id, payroll_result_id, item_code, amount)
                VALUES (@id, @result, 'P3D_DED', -700)
                """, new { id = Guid.CreateVersion7(), result = resultId });

            await EnableAsync(PayrollCheckCodes.SuspectDeductions, threshold: 50m,
                threshold2: 0m, appliesTo: PayrollCheckAppliesTo.AllActive);
            var findings = await Service().RunPreApprovalChecksAsync(run);
            var finding = Assert.Single(findings,
                f => f.CheckCode == PayrollCheckCodes.SuspectDeductions);
            Assert.Contains("خصم تجريبي", finding.Message);

            await Service().RecordFindingsAsync(run.Id, findings);
            var runRepo = new PayrollRunRepository(_db.Factory);
            var issue = Assert.Single(await runRepo.ListIssuesAsync(run.Id));
            Assert.Equal("VAL_SUSPECT_DEDUCTIONS", issue.Code);
            var actor = await _db.AdminActorAsync();
            Assert.True(await runRepo.OverrideIssueAsync(issue.Id, "مبرر موثق", actor.UserId));

            // إعادة التوليد لا تُحيي الملاحظة المتجاوَزة ولا تكررها.
            await Service().RecordFindingsAsync(run.Id,
                await Service().RunPreApprovalChecksAsync(run));
            var after = await runRepo.ListIssuesAsync(run.Id);
            Assert.Single(after);
            Assert.True(after[0].IsOverridden);
            _ = itemId;
        }
        finally { await DisableAllAsync(); }
    }
}
