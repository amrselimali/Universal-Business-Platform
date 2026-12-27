using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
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

        // الحساب من ربط الترحيل (0369): بلا ربط يُرفض، والملاحظات إجبارية.
        var unlinked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateEmployeeDeductionAsync(admin,
                new EmployeeDeductionExpenseInput
                {
                    BranchId = branch, SupplierId = supplier.Id,
                    EmployeeId = employee, Amount = 300, Notes = "علاج خارجي"
                }));
        Assert.Equal("validation.employee_deduction_account_missing", unlinked.Code);
        await _db.AccountingSettings().SetDefaultAsync(admin,
            PostingKeys.EmployeeDeductionExpense, chart["5200"].Id);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateEmployeeDeductionAsync(admin,
                new EmployeeDeductionExpenseInput
                {
                    BranchId = branch, SupplierId = supplier.Id,
                    EmployeeId = employee, Amount = 300, Notes = "  "
                }));

        // الزر في إعدادات الأزرار بخلاياه، بلا خلية حساب أو ملاحظات.
        var definition = (await _db.BuiltinButtons().ListAsync(admin))
            .Single(d => d.ButtonKey == BuiltinExpenseButtons.EmployeeDeduction);
        Assert.Equal(new[] { "branch", "supplier", "employee", "amount" },
            definition.Cells.Select(c => c.CellKey).ToArray());
        definition.Cells.Single(c => c.CellKey == "supplier").Show = false;
        definition.Cells.Single(c => c.CellKey == "supplier").DefaultValue =
            supplier.Id.ToString();
        definition.Cells.Single(c => c.CellKey == "supplier").Label = "جهة العلاج";
        await _db.BuiltinButtons().SaveAsync(admin, definition);
        var saved = (await _db.BuiltinButtons().ListAsync(admin))
            .Single(d => d.ButtonKey == BuiltinExpenseButtons.EmployeeDeduction);
        Assert.Equal("جهة العلاج",
            saved.Cells.Single(c => c.CellKey == "supplier").Label);

        // مستخدم عادي بلا صلاحية الافتراضيات: المورد المخفي يعمل بقيمته.
        var userId = await _db.CreateUserAsync("ed-user-69", "Test-User!2026",
            new[] { branch });
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES ('ED-R-69', 'ED-R-69') RETURNING id");
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in new[] { ActionCodes.View, ActionCodes.Create })
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new { roleId, screen = ScreenCodes.OperatingExpenses, action });
        Ubp.Application.Services.PermissionService.InvalidateAll();
        var user = new ActorContext
        {
            UserId = userId, Username = "ed-user-69", Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
        var expense = await _db.OperatingExpenses().CreateEmployeeDeductionAsync(user,
            new EmployeeDeductionExpenseInput
            {
                BranchId = branch, EmployeeId = employee,
                Amount = 300, Notes = "علاج خارجي"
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
