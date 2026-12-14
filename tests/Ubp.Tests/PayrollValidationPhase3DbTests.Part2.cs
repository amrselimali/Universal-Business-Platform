using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء مخرجات المرحلة 3 (0288) من اختبارات قاعدة البيانات.</summary>
public sealed partial class PayrollValidationPhase3DbTests
{
    [Fact]
    public async Task Payslip_names_grouping_register_totals_and_plan_cap()
    {
        var seed = await SeedAsync("P3E");
        var run = Run(seed.BranchId);
        await SqlAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'posted', @branch, @from, @to, @from, @to)
            """, new
        {
            id = run.Id, branch = seed.BranchId, from = run.SalaryFrom, to = run.SalaryTo
        });
        var basicId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, name_en, category_code)
            VALUES (@id, 'P3E_BASIC', 'الراتب الأساسي', 'Basic salary', 'earning')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var absenceId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, name_en, category_code)
            VALUES (@id, 'P3E_ABS', 'خصم غياب', 'Absence deduction', 'deduction')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var lateId = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, name_en, category_code)
            VALUES (@id, 'P3E_LATE', 'خصم تأخير', 'Lateness deduction', 'deduction')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var resultId = await SqlGuidAsync("""
            INSERT INTO payroll_results (id, payroll_run_id, employee_id,
                currency_code, gross_amount, deductions_amount, net_amount,
                calculation_version)
            VALUES (@id, @run, @employee, 'EGP', 5000, 300, 4700, 'test') RETURNING id
            """, new { id = Guid.CreateVersion7(), run = run.Id, employee = seed.EmployeeId });
        await SqlAsync("""
            INSERT INTO payroll_result_details (id, payroll_result_id, item_code, amount)
            VALUES (@a, @result, 'P3E_BASIC', 5000), (@b, @result, 'P3E_ABS', -200),
                   (@c, @result, 'P3E_LATE', -100)
            """, new
        {
            a = Guid.CreateVersion7(), b = Guid.CreateVersion7(),
            c = Guid.CreateVersion7(), result = resultId
        });

        var reporting = new PayrollReportingService(
            new PayrollReportingRepository(_db.Factory),
            new PayrollRunRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory), Repo());
        var lines = await reporting.PayslipAsync(run.Id, seed.EmployeeId);
        Assert.Contains(lines, l => l.DisplayName() == "الراتب الأساسي");
        Assert.DoesNotContain(lines, l => l.DisplayName() == "P3E_BASIC");

        // تجميع بنود الحضور المختارة في بند واحد بمجموعها.
        var actor = await _db.AdminActorAsync();
        var settings = await Repo().GetOutputSettingsAsync();
        settings.GroupAttendanceItems = true;
        await Service().SaveOutputSettingsAsync(settings,
            new[] { absenceId, lateId }, actor);
        try
        {
            lines = await reporting.PayslipAsync(run.Id, seed.EmployeeId);
            var group = Assert.Single(lines, l => l.IsGroup);
            Assert.Equal(-300m, group.Amount);
            Assert.Equal(settings.AttendanceGroupLabelAr, group.DisplayName());
            Assert.Equal(2, lines.Count);
        }
        finally
        {
            settings.GroupAttendanceItems = false;
            await Service().SaveOutputSettingsAsync(settings,
                Array.Empty<Guid>(), actor);
        }

        var csv = await reporting.ExportRegisterCsvAsync(run.Id);
        Assert.Contains("الإجمالي", csv);
        Assert.Contains("4700.00", csv);

        // خطة سداد تتجاوز الصافي مرفوضة، وضمنه تُحفظ بعمولتها.
        var plans = new PayrollPaymentPlanService(Repo(),
            new PayrollRunRepository(_db.Factory),
            new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
            new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))));
        await Assert.ThrowsAnyAsync<Exception>(() => plans.SaveAsync(
            new PayrollPaymentPlanLine
            {
                PayrollRunId = run.Id, EmployeeId = seed.EmployeeId,
                MethodCode = "CASH", Amount = 4800m
            }, actor));
        await plans.SaveAsync(new PayrollPaymentPlanLine
        {
            PayrollRunId = run.Id, EmployeeId = seed.EmployeeId,
            MethodCode = "BANK", Amount = 2000m, TransferFee = 15m
        }, actor);
        var saved = Assert.Single(await plans.ListAsync(run.Id));
        Assert.Equal(15m, saved.TransferFee);
        _ = basicId;
    }
}
