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
        Assert.Equal(new[] { "branch", "supplier", "employee", "treasury", "amount" },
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

    [Fact]
    public async Task Deduction_expense_paid_from_treasury_moves_it_once_and_guard_refuses_over_available()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ED-B-70", "فرع يخصم من خزينة");
        var employee = await _db.CreateEmployeeAsync("ED-E-70", "موظفة صرف خزينة", branch);
        await using var connection = await _db.Factory.OpenAsync();
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "ED-S-70", NameAr = "مورد علاج نقدي" });
        await _db.AccountingSettings().SetDefaultAsync(admin,
            PostingKeys.EmployeeDeductionExpense, chart["5200"].Id);
        var treasuryId = await _db.CreateTreasuryAsync(admin.UserId, branch,
            "ED-T-70", chart["1101"].Id);
        await _db.TreasuryRepo.CreateMethodAsync(Guid.CreateVersion7(),
            new TreasuryMethodInput
            {
                TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي",
                MethodType = PaymentMethodTypes.Cash
            }, admin.UserId);

        // عدّ سابق 1000 ثم شفت جديد: متاح الخزينة 1000.
        var shifts = _db.TreasuryService();
        var first = await shifts.OpenShiftAsync(admin,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await shifts.CloseShiftAsync(admin, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = treasuryId, CountedCash = 1000 } });
        var shift = await shifts.OpenShiftAsync(admin,
            new ShiftInput { NormalShift = true, BranchId = branch });
        // إدارة الوقت بعد إقفال الشفت الأول حتى لا يمنع جدول دوام الغد الإقفال.
        await connection.ExecuteAsync("""
            INSERT INTO payroll_employee_profiles
                (employee_id, status, time_management_enabled)
            VALUES (@employee, 'approved', true)
            ON CONFLICT (employee_id) DO UPDATE
                SET status = 'approved', time_management_enabled = true
            """, new { employee });

        // فوق المتاح يُرفض ولا ينشئ مصروفاً ولا سلفة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateEmployeeDeductionAsync(admin,
                new EmployeeDeductionExpenseInput
                {
                    BranchId = branch, SupplierId = supplier.Id,
                    EmployeeId = employee, TreasuryId = treasuryId,
                    Amount = 1001, Notes = "علاج فوق المتاح"
                }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM operating_expenses WHERE branch_id = @branch",
            new { branch }));

        // بخزينة: صرف فوري منها وسلفة واحدة بنفس المبلغ على الموظف.
        var expense = await _db.OperatingExpenses().CreateEmployeeDeductionAsync(admin,
            new EmployeeDeductionExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id,
                EmployeeId = employee, TreasuryId = treasuryId,
                Amount = 300, Notes = "علاج خارجي نقدي"
            });
        Assert.Equal(treasuryId, expense.TreasuryId);
        Assert.NotNull(expense.EmployeeAdvanceId);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM employee_advances
            WHERE employee_id = @employee AND amount = 300
            """, new { employee }));

        // يظهر فوراً أول صف في جدول مصروفات التشغيل (الكل ونوع الزر).
        foreach (var type in new string?[]
                 { null, BuiltinExpenseButtons.EmployeeDeduction })
        {
            var page = await _db.OperatingExpenses().ListPageAsync(admin,
                new[] { branch }, null, null, type, null, null, null, 1, 25);
            Assert.Equal(expense.Id, page.Items[0].Expense!.Id);
        }

        // تقرير الشفت: مرة واحدة باسمه والموظف والخزينة، والمتوقع نقص
        // 300 مرة واحدة (1000 - 300) بلا خصم ثانٍ من السلفة.
        var report = await shifts.GetShiftReportAsync(admin, shift.Id);
        var row = Assert.Single(report.Expenses, r => r.Amount == 300m);
        Assert.Contains("يخصم من موظف", row.Description);
        Assert.Contains("موظفة صرف خزينة", row.Description);
        Assert.Equal("خزينة ED-T-70", row.TreasuryName);
        var count = report.CashCounts.Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(1000m, count.OpeningCash);
        Assert.Equal(700m, count.ExpectedCash);

        // بلا خزينة يبقى آجلاً على المورد كما كان، ولا يحرّك المتوقع.
        var deferred = await _db.OperatingExpenses().CreateEmployeeDeductionAsync(admin,
            new EmployeeDeductionExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id,
                EmployeeId = employee, Amount = 100, Notes = "علاج خارجي آجل"
            });
        Assert.Null(deferred.TreasuryId);
        Assert.NotNull(deferred.EmployeeAdvanceId);
        var after = await shifts.GetShiftReportAsync(admin, shift.Id);
        Assert.Equal(700m, after.CashCounts
            .Single(c => c.TreasuryId == treasuryId).ExpectedCash);
    }
}
