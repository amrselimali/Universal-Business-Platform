using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0370 — خيار «لا يظهر الموظف الذي كل أعمدته صفر» في إعدادات
/// المخرجات: مطفأ افتراضياً، وعند تفعيله يختفي الصفري وحده من
/// تصدير السجل CSV ومصنف Excel، ومن له أي رقم غير صفر يظهر،
/// والإجماليات وعدد الموظفين من النتائج المخزنة بلا تغيير،
/// وإطفاؤه يعيد الصفري.
/// </summary>
public sealed class PayrollHideZeroEmployeesTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollHideZeroEmployeesTests(TestDb db) => _db = db;

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    [Fact]
    public async Task Hide_zero_employees_option_filters_exports_only()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("HZ", "فرع إخفاء الصفري");
        var employees = new Dictionary<string, Guid>();
        foreach (var (code, name) in new[]
                 {
                     ("HZ-ZERO", "صفري الأعمدة"), ("HZ-PAID", "له مبلغ"),
                     ("HZ-INFO", "له رقم معلوماتي")
                 })
        {
            var id = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
            {
                Code = code, NameAr = name, BranchId = branch,
                HireDate = new DateTime(2025, 1, 1), IsActive = true
            }, actor.UserId);
            employees[code] = id;
        }

        var runId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                    '2026-11-24', '2026-12-23')
            """, new { id = runId, branch });
        foreach (var (code, gross, net, detail) in new[]
                 {
                     ("HZ-ZERO", 0m, 0m, 0m), ("HZ-PAID", 1000m, 1000m, 1000m),
                     ("HZ-INFO", 0m, 0m, 50m)
                 })
        {
            var resultId = Guid.CreateVersion7();
            await SqlAsync("""
                INSERT INTO payroll_results (id, payroll_run_id, employee_id,
                    currency_code, gross_amount, deductions_amount, net_amount,
                    calculation_version)
                VALUES (@id, @run, @employee, 'EGP', @gross, 0, @net, 'test')
                """, new
            {
                id = resultId, run = runId, employee = employees[code], gross, net
            });
            await SqlAsync("""
                INSERT INTO payroll_result_details (id, payroll_result_id, item_code, amount)
                VALUES (@id, @result, 'HZ_ITEM', @detail)
                """, new { id = Guid.CreateVersion7(), result = resultId, detail });
        }

        var validation = new PayrollValidationRepository(_db.Factory);
        var reporting = new PayrollReportingService(
            new PayrollReportingRepository(_db.Factory),
            new PayrollRunRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory), validation);
        var settings = await validation.GetOutputSettingsAsync();
        Assert.False(settings.HideZeroEmployees);

        var csv = await reporting.ExportRegisterCsvAsync(runId);
        Assert.Contains("صفري الأعمدة", csv);

        settings.HideZeroEmployees = true;
        await validation.SaveOutputSettingsAsync(settings, actor.UserId);
        try
        {
            csv = await reporting.ExportRegisterCsvAsync(runId);
            Assert.DoesNotContain("صفري الأعمدة", csv);
            Assert.Contains("له مبلغ", csv);
            Assert.Contains("له رقم معلوماتي", csv);
            Assert.Contains("1000.00", csv);

            var workbook = await reporting.ExportWorkbookXmlAsync(runId);
            var registerSheet = workbook.Split("Register")[1].Split("Insurance")[0];
            Assert.DoesNotContain("صفري الأعمدة", registerSheet);
            Assert.Contains("له مبلغ", registerSheet);
            Assert.Contains(">3</Data>", workbook);

            var register = await reporting.RegisterAsync(runId);
            Assert.Equal(3, register.Count);
        }
        finally
        {
            settings.HideZeroEmployees = false;
            await validation.SaveOutputSettingsAsync(settings, actor.UserId);
        }

        csv = await reporting.ExportRegisterCsvAsync(runId);
        Assert.Contains("صفري الأعمدة", csv);
    }
}
