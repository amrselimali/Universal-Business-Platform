using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// الكود اليدوي لترتيب الموظفين في الكشوف (0289): المرقّم أولاً تصاعدياً،
/// وغير المرقّم أخيراً، والتكرار مسموح بترتيب ثانوي بالكود الحالي،
/// والحقل يُحفظ ويُمسح من ملف الموظف.
/// </summary>
public sealed class PayrollManualSortCodeTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollManualSortCodeTests(TestDb db) => _db = db;

    private static readonly string[] Expected = { "MS-C", "MS-B", "MS-D", "MS-A", "MS-E" };

    private async Task<(Guid RunId, Dictionary<string, Guid> Ids)> SeedAsync()
    {
        var branch = await _db.CreateBranchAsync("MS1", "فرع الترتيب اليدوي");
        var actor = await _db.AdminActorAsync();
        // A/E بلا كود يدوي، C=1، B/D=2 (تكرار مقصود لاختبار الترتيب الثانوي).
        var manual = new Dictionary<string, string?>
        {
            ["MS-A"] = null, ["MS-B"] = "2", ["MS-C"] = "1", ["MS-D"] = "2", ["MS-E"] = null
        };
        var ids = new Dictionary<string, Guid>();
        foreach (var (code, sort) in manual)
        {
            var id = Guid.CreateVersion7();
            ids[code] = id;
            await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
            {
                Code = code, NameAr = $"موظف ترتيبيدوي {code}", BranchId = branch,
                HireDate = new DateTime(2025, 1, 1), IsActive = true, ManualSortCode = sort
            }, actor.UserId);
        }

        var runId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs
                (id, status, run_type, branch_id, salary_from, salary_to,
                 variables_from, variables_to, created_by)
            VALUES (@runId, 'posted', 'REGULAR', @branch, '2026-02-01', '2026-02-28',
                    '2026-02-01', '2026-02-28', @userId)
            """, new { runId, branch, userId = actor.UserId });
        foreach (var (code, id) in ids)
        {
            await connection.ExecuteAsync("""
                INSERT INTO payroll_results
                    (id, payroll_run_id, employee_id, currency_code, gross_amount,
                     deductions_amount, net_amount, calculation_version)
                VALUES (@id, @runId, @emp, 'EGP', 5000, 0, 5000, 'test');
                INSERT INTO payroll_payments
                    (id, payroll_run_id, employee_id, payment_method_code, amount,
                     currency_code, status, idempotency_key, paid_at)
                VALUES (@payId, @runId, @emp, 'CASH', 100, 'EGP', 'paid', @key, now());
                INSERT INTO payroll_payment_plan_lines
                    (id, payroll_run_id, employee_id, method_code, amount)
                VALUES (@planId, @runId, @emp, 'CASH', 4900)
                """, new
            {
                id = Guid.CreateVersion7(), payId = Guid.CreateVersion7(),
                planId = Guid.CreateVersion7(), runId, emp = id, key = $"ms:{runId}:{code}"
            });
        }
        return (runId, ids);
    }

    [Fact]
    public async Task Statements_follow_manual_code_then_employee_code()
    {
        var (runId, ids) = await SeedAsync();
        var runs = new PayrollRunRepository(_db.Factory);
        var reports = new PayrollReportingRepository(_db.Factory);
        var validation = new PayrollValidationRepository(_db.Factory);
        var foundation = new PayrollFoundationRepository(_db.Factory);
        var codeById = ids.ToDictionary(x => x.Value, x => x.Key);

        var results = await runs.ListResultsAsync(runId);
        Assert.Equal(Expected, results.Select(r => r.EmployeeCode).ToArray());
        Assert.Equal(new string?[] { "1", "2", "2", null, null },
            results.Select(r => r.ManualSortCode).ToArray());

        var register = await reports.RegisterAsync(runId);
        Assert.Equal(Expected, register.Select(r => r.Code).ToArray());

        var payments = await runs.ListPaymentsAsync(runId);
        Assert.Equal(Expected, payments.Select(p => codeById[p.EmployeeId]).ToArray());

        var plan = await validation.ListPlanLinesAsync(runId);
        Assert.Equal(Expected, plan.Select(p => p.EmployeeCode).ToArray());

        var profiles = await foundation.ListProfilesAsync(null, "ترتيبيدوي");
        Assert.Equal(Expected, profiles.Select(p => p.Code).ToArray());

        // الملف البنكي: المتبقي 4900 لكل موظف، بنفس ترتيب الكود اليدوي.
        var reporting = new PayrollReportingService(reports, runs,
            new PayrollStatutoryRepository(_db.Factory));
        var csv = await reporting.ExportBankFileCsvAsync(runId);
        var positions = Expected.Select(c => csv.IndexOf(c, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, p => Assert.True(p >= 0));
        Assert.Equal(positions.OrderBy(p => p).ToArray(), positions);
    }

    [Fact]
    public async Task Manual_code_is_saved_and_cleared()
    {
        var branch = await _db.CreateBranchAsync("MS2", "فرع حفظ الكود اليدوي");
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = "MS-SAVE", NameAr = "موظف حفظ الكود", BranchId = branch,
            IsActive = true, ManualSortCode = "7"
        }, actor.UserId);
        Assert.Equal("7", (await _db.EmployeeRepo.GetAsync(id))!.ManualSortCode);

        // المسح من مسار ملف المرتبات (نفس ما تفعله شاشة موظفي المرتبات).
        var foundation = new PayrollFoundationRepository(_db.Factory);
        await foundation.UpdateManualSortCodeAsync(id, null);
        Assert.Null((await _db.EmployeeRepo.GetAsync(id))!.ManualSortCode);
        Assert.Null((await foundation.GetProfileRowAsync(id))!.ManualSortCode);

        // إعادة الترقيم ثم المسح من مسار تعديل الموظف العام.
        await foundation.UpdateManualSortCodeAsync(id, "3");
        var current = await _db.EmployeeRepo.GetAsync(id);
        Assert.Equal("3", current!.ManualSortCode);
        var updated = await _db.EmployeeRepo.UpdateAsync(id, current.Version, new EmployeeInput
        {
            Code = current.Code, NameAr = current.NameAr, BranchId = branch,
            IsActive = true, ManualSortCode = null
        }, actor.UserId);
        Assert.Null(updated!.ManualSortCode);
    }
}
