using Dapper;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// زر «يخصم من موظف» (0368): مصروف علاجي خارجي آجل على المورد بلا خزينة
/// مربوط بسلفة بنفس المبلغ على موظف مفعّل خاضع لإدارة الوقت بالفرع،
/// مصدرها حساب المصروف، فيظهر في مصروفات الشفت مرة واحدة ولا يؤثر في
/// أرصدة الخزائن.
/// </summary>
public sealed class EmployeeDeductionExpenseTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public EmployeeDeductionExpenseTests(TestDb db) => _db = db;

    [Fact]
    public async Task Deduction_expense_links_advance_and_shift_once_without_treasury()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ED-B-68", "فرع يخصم من موظف");
        var employee = await _db.CreateEmployeeAsync("ED-E-68", "موظفة العلاج الخارجي", branch);
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_employee_profiles
                (employee_id, status, time_management_enabled)
            VALUES (@employee, 'approved', true)
            ON CONFLICT (employee_id) DO UPDATE
                SET status = 'approved', time_management_enabled = true
            """, new { employee });
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "ED-S-68", NameAr = "مورد علاج خارجي" });
        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(admin,
            new ShiftInput { NormalShift = true, BranchId = branch });

        var expense = await _db.OperatingExpenses().CreateEmployeeDeductionAsync(admin,
            new EmployeeDeductionExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, EmployeeId = employee,
                AccountId = chart["5200"].Id, Amount = 300, Notes = "علاج خارجي"
            });

        Assert.Null(expense.TreasuryId);
        Assert.NotNull(expense.EmployeeAdvanceId);
        var advance = await connection.QuerySingleAsync<(Guid? TreasuryId,
            Guid? CreditAccountId, decimal Amount, string Status)>("""
            SELECT treasury_id AS TreasuryId, credit_account_id AS CreditAccountId,
                   amount AS Amount, status AS Status
            FROM employee_advances WHERE id = @id
            """, new { id = expense.EmployeeAdvanceId });
        Assert.Null(advance.TreasuryId);
        Assert.Equal(chart["5200"].Id, advance.CreditAccountId);
        Assert.Equal(300m, advance.Amount);

        var report = await shifts.GetShiftReportAsync(admin, shift.Id);
        var row = Assert.Single(report.Expenses, r => r.Amount == 300m);
        Assert.Contains("يخصم من موظف", row.Description);
        Assert.Contains("موظفة العلاج الخارجي", row.Description);
        Assert.Null(row.TreasuryName);
    }
}
