using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0301 على قاعدة حقيقية: الجلسة المرحّلة غير المسوّاة حتى نهاية فترة
/// المتغيرات مستحقة الخصم، والمسودة والمستقبلية لا، والاستهلاك مسجل
/// فلا تخصم الجلسة في دورة لاحقة، وإعادة حساب الدورة نفسها تعيد نفس
/// الخصم، وتفصيل الرقم بكل جلسة ومجموع مطابق.
/// </summary>
public sealed class PayrollEmployeeSessionDeductionDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollEmployeeSessionDeductionDbTests(TestDb db) => _db = db;

    private async Task<Guid> GuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    [Fact]
    public async Task Posted_sessions_deduct_once_with_detail()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("ESD", "فرع جلسات");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "ESD-1", NameAr = "موظف جلسات", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var account = await GuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, account_type)
            VALUES (@id, 'ESD-ACC', 'حساب جلسات الموظفين', '/ESD-ACC/', 'asset_current')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var itemRow = await _db.CreateItemAsync("ESD-SVC", "خدمة جلسة");
        var item = itemRow.Id;
        var unit = itemRow.BaseUnitId;

        async Task SessionAsync(string docNo, DateOnly date, decimal amount, string status) =>
            await GuidAsync("""
                INSERT INTO employee_sessions
                    (id, branch_id, doc_no, session_date, employee_id, employee_name,
                     item_id, item_name, unit_id, quantity, unit_price,
                     net_amount, total_amount, account_id, status)
                VALUES (@id, @branch, @docNo, @date, @employeeId, 'موظف جلسات',
                        @item, 'خدمة جلسة', @unit, 1, @amount, @amount, @amount,
                        @account, @status)
                RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch, docNo, date, employeeId,
                item, unit, amount, account, status
            });

        await SessionAsync("ESD-A", new DateOnly(2026, 12, 5), 300m, "posted");
        await SessionAsync("ESD-B", new DateOnly(2026, 12, 20), 450.50m, "posted");
        await SessionAsync("ESD-DRAFT", new DateOnly(2026, 12, 10), 999m, "draft");
        await SessionAsync("ESD-FUTURE", new DateOnly(2027, 1, 5), 888m, "posted");

        var operations = new PayrollOperationsRepository(_db.Factory);
        var to = new DateOnly(2026, 12, 23);
        var due = await operations.ListDueEmployeeSessionsAsync(employeeId, to);
        Assert.Equal(2, due.Count);
        Assert.Equal(750.50m, due.Sum(x => x.DueAmount));

        // بند النظام مزروع بالترحيل 0301.
        var sessionItem = await GuidAsync(
            "SELECT id FROM payroll_items WHERE code = 'EMPLOYEE_SESSION_DEDUCTION'",
            new { });
        var runId = Guid.CreateVersion7();
        var advances = new EmployeeAdvanceRepository(_db.Factory);
        var touched = await advances.ConsumePayrollDeductionsAsync(
            new PayrollEngineConsumptionInput(runId, employeeId, to,
                null, null, null, null,
                Array.Empty<DueAdvanceInstallmentRow>(), Array.Empty<DuePenaltyRow>(),
                0m, 0m, sessionItem, account, due, 750.50m), actor.UserId);
        Assert.Equal(2, touched);

        // دورة لاحقة: لا خصم مزدوج. إعادة حساب الدورة نفسها: نفس الخصم.
        Assert.Empty(await operations.ListDueEmployeeSessionsAsync(employeeId, to));
        var recalc = await operations.ListDueEmployeeSessionsAsync(employeeId, to, runId);
        Assert.Equal(750.50m, recalc.Sum(x => x.DueAmount));

        // تفصيل الرقم: كل جلسة بتاريخها وقيمتها والمجموع مطابق.
        var configuration = new PayrollConfigurationRepository(_db.Factory);
        var detail = new PayrollAmountDetailService(_db.Factory, configuration);
        await GuidAsync("""
            INSERT INTO payroll_runs
                (id, branch_id, salary_from, salary_to, variables_from, variables_to, status)
            VALUES (@id, @branch, '2026-12-01', '2026-12-31', '2026-11-24', '2026-12-23', 'calculated')
            RETURNING id
            """, new { id = runId, branch });
        var lines = await detail.ListSourceLinesAsync(
            runId, employeeId, "EMPLOYEE_SESSION_DEDUCTION", 750.50m);
        Assert.Equal(750.50m, lines.Where(l => !l.IsInfo).Sum(l => l.Amount));
        Assert.Contains(lines, l => l.Date == new DateOnly(2026, 12, 5));
        Assert.Contains(lines, l => l.Date == new DateOnly(2026, 12, 20));
    }
}
