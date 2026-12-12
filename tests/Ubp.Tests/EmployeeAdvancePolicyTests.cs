using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// سياسة السلف (تعديل 0280): **لا يشترط عقد مرتب** — الشرط الوحيد أن الموظف مسجل
/// ونشط في شاشة الموظفين. العقد (إن وُجد معتمدًا) يُستخدم لحساب حد الأشهر فقط،
/// وبلا عقد يُطبَّق السقف المطلق max_amount إن حُدِّد.
/// </summary>
public sealed class EmployeeAdvancePolicyTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public EmployeeAdvancePolicyTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid TreasuryId, Guid EmployeeId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeAdvances,
            chart["5300"].Id);

        var branch = await _db.CreateBranchAsync("EAP-B-" + suffix, "فرع سياسة سلف " + suffix);
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "EAP-T-" + suffix, NameAr = "خزينة سياسة " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);
        await _db.TreasuryRepo.CreateMethodAsync(Guid.CreateVersion7(), new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 100000);

        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "EAP-E-" + suffix, NameAr = "موظف سياسة " + suffix }, actor.UserId);

        return new Fixture(branch, treasuryId, employeeId);
    }

    private static async Task SetLoanSettingsAsync(decimal maxMonths, decimal? maxAmount,
        bool allowMultipleOpen, string limitScope)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var exists = await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM payroll_loan_settings");
        if (exists == 0)
            await connection.ExecuteAsync("""
                INSERT INTO payroll_loan_settings
                    (max_months, max_amount, allow_multiple_open, limit_scope)
                VALUES (@maxMonths, @maxAmount, @allowMultipleOpen, @limitScope)
                """, new { maxMonths, maxAmount, allowMultipleOpen, limitScope });
        else
            await connection.ExecuteAsync("""
                UPDATE payroll_loan_settings
                SET max_months = @maxMonths, max_amount = @maxAmount,
                    allow_multiple_open = @allowMultipleOpen, limit_scope = @limitScope
                """, new { maxMonths, maxAmount, allowMultipleOpen, limitScope });
    }

    private async Task<EmployeeAdvance> CreateDraftAsync(Fixture f, decimal amount)
    {
        var actor = await _db.AdminActorAsync();
        return await new EmployeeAdvanceRepository(_db.Factory).CreateDraftAsync(
            new EmployeeAdvanceInput
            {
                BranchId = f.Branch, EmployeeId = f.EmployeeId, TreasuryId = f.TreasuryId,
                Amount = amount, DocDate = DateTime.Today
            }, actor.UserId);
    }

    private static async Task<int> ContractCountAsync(Guid employeeId)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM employee_contracts WHERE employee_id = @id",
            new { id = employeeId });
    }

    [Fact]
    public async Task Advance_needs_only_an_active_employee_without_any_contract()
    {
        var f = await SetupAsync("1");
        await SetLoanSettingsAsync(3m, null, true, PayrollLoanLimitScopes.AdvanceOnly);

        Assert.Equal(0, await ContractCountAsync(f.EmployeeId));
        var advance = await CreateDraftAsync(f, 1000m);

        Assert.Equal("draft", advance.Status);
        Assert.Equal(1000m, advance.Amount);
    }

    [Fact]
    public async Task Inactive_employee_is_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        await SetLoanSettingsAsync(3m, null, true, PayrollLoanLimitScopes.AdvanceOnly);
        await _db.EmployeeRepo.SetActiveAsync(f.EmployeeId, false, actor.UserId);

        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CreateDraftAsync(f, 100m));
        Assert.Equal("validation.employee_not_active", ex.Code);
    }

    [Fact]
    public async Task Without_contract_only_the_absolute_cap_applies()
    {
        var f = await SetupAsync("3");
        await SetLoanSettingsAsync(3m, 500m, true, PayrollLoanLimitScopes.AdvanceOnly);

        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CreateDraftAsync(f, 600m));
        Assert.Equal("validation.advance_limit_exceeded", over.Code);

        var accepted = await CreateDraftAsync(f, 400m);
        Assert.Equal(400m, accepted.Amount);
    }

    [Fact]
    public async Task Approved_contract_salary_is_used_for_the_months_limit_when_present()
    {
        var f = await SetupAsync("4");
        await SetLoanSettingsAsync(3m, null, true, PayrollLoanLimitScopes.AdvanceOnly);

        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync("""
                INSERT INTO employee_contracts
                    (id, employee_id, effective_from, currency_code, gross_salary,
                     insurable_salary, is_approved)
                VALUES (@id, @employee, current_date - 1, 'EGP', 1000, 1000, true)
                """, new { id = Guid.CreateVersion7(), employee = f.EmployeeId });
        }

        // الحد = 3 × 1000 = 3000.
        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CreateDraftAsync(f, 3500m));
        Assert.Equal("validation.advance_limit_exceeded", over.Code);

        var accepted = await CreateDraftAsync(f, 2500m);
        Assert.Equal(2500m, accepted.Amount);
    }

    /// <summary>
    /// الراتب الشهري = **مجموع البنود الثابتة المسجَّلة للموظف في شاشة الموظف (المرتبات)**
    /// — بلا أي عقد مرتب — 0281.
    /// </summary>
    [Fact]
    public async Task Monthly_salary_comes_from_the_employee_fixed_payroll_items()
    {
        var f = await SetupAsync("5");
        await SetLoanSettingsAsync(3m, null, true, PayrollLoanLimitScopes.AdvanceOnly);

        var itemId = Guid.CreateVersion7();
        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync("""
                INSERT INTO payroll_items
                    (id, code, name_ar, category_code, is_variable, affects_net_salary,
                     is_taxable, is_insurable, employer_borne, is_active)
                VALUES (@id, 'BASIC-EAP5', 'راتب أساسي', 'earning', false, true,
                        false, false, false, true)
                """, new { id = itemId });
            await connection.ExecuteAsync("""
                INSERT INTO payroll_employee_items
                    (employee_id, payroll_item_id, is_active, amount)
                VALUES (@employee, @item, true, 1000)
                """, new { employee = f.EmployeeId, item = itemId });
        }

        // الحد = 3 × 1000 (من بنود الموظف الثابتة، وبدون أي عقد).
        Assert.Equal(0, await ContractCountAsync(f.EmployeeId));
        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CreateDraftAsync(f, 3500m));
        Assert.Equal("validation.advance_limit_exceeded", over.Code);

        var accepted = await CreateDraftAsync(f, 2500m);
        Assert.Equal(2500m, accepted.Amount);
    }

    /// <summary>بنود غير الدخل أو المحمّلة على الشركة لا تدخل في الراتب ⇒ لا حد مبلغ (0281).</summary>
    [Fact]
    public async Task Employer_borne_and_non_earning_items_do_not_count_in_the_salary()
    {
        var f = await SetupAsync("6");
        await SetLoanSettingsAsync(3m, null, true, PayrollLoanLimitScopes.AdvanceOnly);

        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var employerBorne = Guid.CreateVersion7();
            await connection.ExecuteAsync("""
                INSERT INTO payroll_items
                    (id, code, name_ar, category_code, is_variable, affects_net_salary,
                     is_taxable, is_insurable, employer_borne, is_active)
                VALUES (@id, 'EMP-BORNE-6', 'تأمين الشركة', 'earning', false, true,
                        false, false, true, true)
                """, new { id = employerBorne });
            await connection.ExecuteAsync("""
                INSERT INTO payroll_employee_items
                    (employee_id, payroll_item_id, is_active, amount)
                VALUES (@employee, @item, true, 5000)
                """, new { employee = f.EmployeeId, item = employerBorne });
        }

        // لا راتب صالح ولا عقد ولا سقف مطلق ⇒ لا حد مبلغ.
        var accepted = await CreateDraftAsync(f, 99999m);
        Assert.Equal(99999m, accepted.Amount);
    }
}
