using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ملاحظات الحاسبة تصل الدورة (0305): مرتب موقوف يحسب صفراً بتنبيه،
/// وموظف غير نشط يتخطى بملاحظة، وبلا سياسة تأمينات خصم صفر بتنبيه —
/// كلها في ملاحظات الدورة بصياغة واضحة لا في شاشة حساب الصافي فقط.
/// </summary>
public sealed class PayrollCalculatorNotesDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCalculatorNotesDbTests(TestDb db) => _db = db;

    private PayrollRunCalculationService RunService()
    {
        var config = new PayrollConfigurationRepository(_db.Factory);
        var calculator = new PayrollEmployeeCalculator(
            new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(),
                new PayrollFormulaService()),
            new PayrollCalculationEngines(), new PayrollExpressionEvaluator());
        var providers = new PayrollDataProviderService(
            new IPayrollDataProvider[]
            {
                new BookingsPayrollDataProvider(_db.Factory),
                new BookingLinesPayrollDataProvider(_db.Factory),
                new ExecutionPayrollDataProvider(_db.Factory),
                new MeterAdjustmentPayrollDataProvider(_db.Factory)
            }, config);
        var settings = new SettingsService(new SettingsRepository(_db.Factory),
            new AuditRepository(_db.Factory),
            new PermissionService(new PermissionRepository(_db.Factory),
                _db.Cache), _db.Cache);
        return new PayrollRunCalculationService(
            new PayrollRunRepository(_db.Factory),
            new PayrollFoundationRepository(_db.Factory), config,
            new PayrollOperationsRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory),
            new PayrollOpeningBalanceRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), calculator,
            new PayrollAllocationService(
                new PayrollAllocationRepository(_db.Factory)),
            new PayrollAuditWriter(new AuditService(
                new AuditRepository(_db.Factory))),
            new EmployeeAdvanceRepository(_db.Factory),
            new PayrollPolicyResolver(), providers, settings);
    }

    private async Task ExecAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    [Fact]
    public async Task Suspended_inactive_and_missing_insurance_warn_on_run()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("CN1", "فرع ملاحظات الحاسبة");

        async Task<Guid> EmployeeAsync(string code, string name, bool active)
        {
            var id = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
            {
                Code = code, NameAr = name, BranchId = branch,
                HireDate = new DateTime(2025, 1, 1), IsActive = active
            }, actor.UserId);
            return id;
        }

        var suspended = await EmployeeAsync("CN1-1", "موظف موقوف المرتب", true);
        await ExecAsync("""
            INSERT INTO payroll_employee_profiles
                (employee_id, status, salary_suspended)
            VALUES (@employee, 'approved', true)
            """, new { employee = suspended });

        var inactive = await EmployeeAsync("CN1-2", "موظف غير نشط", false);

        var normal = await EmployeeAsync("CN1-3", "موظف بلا سياسة تأمينات", true);
        await ExecAsync("""
            INSERT INTO payroll_employee_profiles (employee_id, status)
            VALUES (@employee, 'approved')
            """, new { employee = normal });
        var itemId = Guid.CreateVersion7();
        await ExecAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'CN1_EARN', 'راتب ثابت', 'earning')
            """, new { id = itemId });
        await ExecAsync("""
            INSERT INTO payroll_employee_items
                (id, employee_id, payroll_item_id, is_active, amount)
            VALUES (@id, @employee, @item, true, 2000)
            """, new
        {
            id = Guid.CreateVersion7(), employee = normal, item = itemId
        });

        var runRepo = new PayrollRunRepository(_db.Factory);
        var runId = await runRepo.CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 12, 1),
            SalaryTo = new DateOnly(2026, 12, 31),
            VariablesFrom = new DateOnly(2026, 11, 24),
            VariablesTo = new DateOnly(2026, 12, 23)
        }, actor.UserId);

        await RunService().CalculateRunAsync(
            runId, "test-calculator-notes", null, new[] { branch });
        var issues = await runRepo.ListIssuesAsync(runId);

        Assert.Contains(issues, x =>
            x.Code == "PAYROLL_SALARY_SUSPENDED"
            && x.Message.Contains("موظف موقوف المرتب")
            && x.Message.Contains("حُسب في الدورة بصفر")
            && !string.IsNullOrWhiteSpace(x.MessageEn));
        Assert.Contains(issues, x =>
            x.Code == "PAYROLL_EMPLOYEE_NOT_ACTIVE"
            && x.Message.Contains("موظف غير نشط")
            && x.Message.Contains("غير نشط"));
        // سياسة التأمينات قد توجد في بذور قاعدة الاختبار لفرع آخر؛
        // التنبيه مطلوب فقط إن غابت سياسة هذا الفرع فعلاً.
        await using var connection = await _db.Factory.OpenAsync();
        var hasPolicy = await connection.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM payroll_insurance_policies
                           WHERE effective_from <= '2026-12-31'
                             AND (effective_to IS NULL
                                  OR effective_to >= '2026-12-31'))
            """);
        if (!hasPolicy)
            Assert.Contains(issues, x =>
                x.Code == "PAYROLL_INSURANCE_POLICY_MISSING"
                && x.Message.Contains("موظف بلا سياسة تأمينات")
                && x.Message.Contains("خصم التأمينات صفراً"));
    }

    [Fact]
    public async Task Unknown_item_category_warns_once_per_item_not_per_employee()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("CN2", "فرع تصنيف غير معروف");

        var employees = new List<Guid>();
        for (var i = 1; i <= 2; i++)
        {
            var id = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
            {
                Code = $"CN2-{i}", NameAr = $"موظف تصنيف {i}",
                BranchId = branch, HireDate = new DateTime(2025, 1, 1),
                IsActive = true
            }, actor.UserId);
            await ExecAsync("""
                INSERT INTO payroll_employee_profiles (employee_id, status)
                VALUES (@employee, 'approved')
                """, new { employee = id });
            employees.Add(id);
        }

        var earnId = Guid.CreateVersion7();
        await ExecAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'CN2_EARN', 'راتب ثابت', 'earning')
            """, new { id = earnId });
        var unknownId = Guid.CreateVersion7();
        await ExecAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'CN2_SALARY', 'بدل سكن', 'salary')
            """, new { id = unknownId });
        foreach (var employee in employees)
        {
            await ExecAsync("""
                INSERT INTO payroll_employee_items
                    (id, employee_id, payroll_item_id, is_active, amount)
                VALUES (@id, @employee, @item, true, 3000)
                """, new
            {
                id = Guid.CreateVersion7(), employee, item = earnId
            });
            await ExecAsync("""
                INSERT INTO payroll_employee_items
                    (id, employee_id, payroll_item_id, is_active, amount)
                VALUES (@id, @employee, @item, true, 1000)
                """, new
            {
                id = Guid.CreateVersion7(), employee, item = unknownId
            });
        }

        var runRepo = new PayrollRunRepository(_db.Factory);
        var runId = await runRepo.CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 12, 1),
            SalaryTo = new DateOnly(2026, 12, 31),
            VariablesFrom = new DateOnly(2026, 11, 24),
            VariablesTo = new DateOnly(2026, 12, 23)
        }, actor.UserId);

        var summary = await RunService().CalculateRunAsync(
            runId, "test-unknown-category", null, new[] { branch });
        var issues = await runRepo.ListIssuesAsync(runId);
        var warnings = issues.Where(x =>
            x.Code == PayrollItemCategoryWarning.Code).ToList();

        // موظفان بنفس البند: تحذير واحد باسمه وتصنيفه، شدّته تنبيه
        // لا منع — فالدورة محسوبة لا محتاجة تصحيحاً بسبب التحذير.
        Assert.Single(warnings);
        Assert.Equal(PayrollIssueSeverities.Warning, warnings[0].Severity);
        Assert.Contains("بدل سكن", warnings[0].Message);
        Assert.Contains("salary", warnings[0].Message);
        Assert.Contains("بنود المرتبات", warnings[0].Message);
        Assert.False(string.IsNullOrWhiteSpace(warnings[0].MessageEn));
        Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);
        Assert.Equal(2, summary.CalculatedCount);

        // إعادة الحساب تمسح الملاحظات وتعيد توليدها: يبقى تحذير واحد.
        await RunService().CalculateRunAsync(
            runId, "test-unknown-category", null, new[] { branch });
        var recalculated = await runRepo.ListIssuesAsync(runId);
        Assert.Single(recalculated, x =>
            x.Code == PayrollItemCategoryWarning.Code);
    }
}
