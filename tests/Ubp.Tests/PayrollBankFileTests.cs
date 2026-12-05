using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ملف الدفع البنكي (بند 20/13.2): صافي المتبقي لكل موظف لم يُصرف بعد، بكوده واسمه
/// ومرجع حتمي — والمدفوع بالكامل لا يظهر. ملف فقط، بلا أي تحويل بنكي.
/// </summary>
public sealed class PayrollBankFileTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollBankFileTests(TestDb db) => _db = db;

    private PayrollReportingService Reporting => new(
        new PayrollReportingRepository(_db.Factory), new PayrollRunRepository(_db.Factory),
        new PayrollStatutoryRepository(_db.Factory));

    [Fact]
    public async Task Bank_file_contains_only_the_unpaid_remaining_balance()
    {
        var branch = await _db.CreateBranchAsync("BF1", "فرع ملف الدفع");
        var actor = await _db.AdminActorAsync();
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(first, new EmployeeInput
        {
            Code = "BF1-A", NameAr = "موظف ملف أول", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        await _db.EmployeeRepo.CreateAsync(second, new EmployeeInput
        {
            Code = "BF1-B", NameAr = "موظف ملف ثانٍ", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);

        var runId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs
                (id, status, run_type, branch_id, salary_from, salary_to,
                 variables_from, variables_to, created_by)
            VALUES (@runId, 'posted', 'REGULAR', @branch, '2026-01-01', '2026-01-31',
                    '2026-01-01', '2026-01-31', @userId)
            """, new { runId, branch, userId = actor.UserId });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_results
                (id, payroll_run_id, employee_id, currency_code, gross_amount, deductions_amount,
                 net_amount, calculation_version)
            VALUES (@id1, @runId, @emp1, 'EGP', 8000, 0, 8000, 'test'),
                   (@id2, @runId, @emp2, 'EGP', 4000, 0, 4000, 'test')
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), runId,
            emp1 = first, emp2 = second });
        // الموظف الأول صُرف بالكامل ⇒ لا يظهر؛ الثاني لم يُصرف ⇒ يظهر بكامل صافيه.
        await connection.ExecuteAsync("""
            INSERT INTO payroll_payments
                (id, payroll_run_id, employee_id, payment_method_code, amount, currency_code,
                 status, idempotency_key, paid_at)
            VALUES (@id, @runId, @emp, 'CASH', 8000, 'EGP', 'paid', @key, now())
            """, new { id = Guid.CreateVersion7(), runId, emp = first, key = "bank:" + runId });

        var csv = await Reporting.ExportBankFileCsvAsync(runId);

        Assert.Contains("EmployeeCode", csv, StringComparison.Ordinal);
        Assert.Contains("BF1-B", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("BF1-A", csv, StringComparison.Ordinal);
        Assert.Contains("4000", csv, StringComparison.Ordinal);
        Assert.Contains($"PAY-{runId:N}-BF1-B", csv, StringComparison.Ordinal);
    }
}
