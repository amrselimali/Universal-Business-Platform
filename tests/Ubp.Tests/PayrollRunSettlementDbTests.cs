using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تسوية يدوية «ضمن المرتب» مرتبطة بدورة وبند تدخل احتساب تلك الدورة
/// فوق مبلغ بندها — حالة صاحب المشروع: تسوية عداد 68.27 على بند جزاءات
/// فعمود جزاءات 68.27 وينقص الصافي بها، وإعادة الاحتساب لا تكررها.
/// </summary>
public sealed class PayrollRunSettlementDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollRunSettlementDbTests(TestDb db) => _db = db;

    private PayrollRunCalculationService RunService()
    {
        var config = new PayrollConfigurationRepository(_db.Factory);
        var calculator = new PayrollEmployeeCalculator(
            new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(),
                new PayrollFormulaService()),
            new PayrollCalculationEngines(), new PayrollExpressionEvaluator());
        var providers = new PayrollDataProviderService(new IPayrollDataProvider[]
        {
            new BookingsPayrollDataProvider(_db.Factory),
            new BookingLinesPayrollDataProvider(_db.Factory),
            new ExecutionPayrollDataProvider(_db.Factory),
            new MeterAdjustmentPayrollDataProvider(_db.Factory)
        }, config);
        var settings = new SettingsService(new SettingsRepository(_db.Factory),
            new AuditRepository(_db.Factory),
            new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Cache);
        return new PayrollRunCalculationService(
            new PayrollRunRepository(_db.Factory),
            new PayrollFoundationRepository(_db.Factory), config,
            new PayrollOperationsRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory),
            new PayrollOpeningBalanceRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), calculator,
            new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
            new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
            new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
            providers, settings);
    }

    [Fact]
    public async Task Manual_payroll_settlement_enters_its_run_item_once()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("RSET1", "فرع تسوية الدورة");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "RSET1-1", NameAr = "هبة فرجينيا", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);

        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@employeeId, 'approved')",
            new { employeeId });
        var earningId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'RSET1_EARN', 'استحقاق ثابت', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var penaltiesId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'RSET1_PEN', 'جزاءات', 'deduction') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_employee_items (id, employee_id, payroll_item_id, is_active, amount)
            VALUES (@id1, @employeeId, @earningId, true, 1000),
                   (@id2, @employeeId, @penaltiesId, true, 0)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
            employeeId, earningId, penaltiesId
        });
        var runId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to, branch_id)
            VALUES (@id, 'draft', '2026-12-01', '2026-12-31', '2026-11-24', '2026-12-23', @branch)
            RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        // تسوية عداد 68.27 «ضمن المرتب» على بند جزاءات في هذه الدورة.
        await connection.ExecuteAsync("""
            INSERT INTO employee_advance_settlements
                (id, doc_no, branch_id, employee_id, settle_date, amount, method,
                 offset_account_id, credit_account_id, payroll_run_id, payroll_item_id,
                 notes, created_by, origin)
            VALUES (@id, 'ADS-RSET1', @branch, @employeeId, '2026-12-23', 68.27, 'payroll',
                    @offset, @credit, @runId, @penaltiesId, 'تسوية عداد 2', @userId, 'manual')
            """, new
        {
            id = Guid.CreateVersion7(), branch, employeeId,
            offset = chart["5300"].Id, credit = chart["1101"].Id,
            runId, penaltiesId, userId = actor.UserId
        });

        var service = RunService();
        await service.CalculateRunAsync(runId, "test-run-settlement", actor, new[] { branch });
        // إعادة الاحتساب: التسوية تدخل مرة واحدة لا مرتين.
        await service.CalculateRunAsync(runId, "test-run-settlement", actor, new[] { branch });

        var penalties = await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(d.amount), 0) FROM payroll_result_details d
            JOIN payroll_results r ON r.id = d.payroll_result_id
            WHERE r.payroll_run_id = @runId AND r.employee_id = @employeeId
              AND d.item_code = 'RSET1_PEN'
            """, new { runId, employeeId });
        Assert.Equal(68.27m, penalties);
        var deductions = await connection.ExecuteScalarAsync<decimal>("""
            SELECT deductions_amount FROM payroll_results
            WHERE payroll_run_id = @runId AND employee_id = @employeeId
            """, new { runId, employeeId });
        Assert.True(deductions >= 68.27m, $"deductions {deductions} below settlement 68.27");
    }
}
