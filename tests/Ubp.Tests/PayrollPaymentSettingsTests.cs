using Dapper;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// طرق سداد الموظفين (0309): شاشة إعدادات السداد، تعبئة خطة السداد من الإعدادات،
/// عمودا رقم الحساب والطريقة في ملف الدفع البنكي، وتقرير التجميع حسب طريقة السداد.
/// </summary>
public sealed class PayrollPaymentSettingsTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollPaymentSettingsTests(TestDb db) => _db = db;

    private IPayrollFoundationRepository Foundation => new PayrollFoundationRepository(_db.Factory);
    private IPayrollRunRepository Runs => new PayrollRunRepository(_db.Factory);
    private IPayrollValidationRepository Validation => new PayrollValidationRepository(_db.Factory);

    /// <summary>طريقة خزينة حقيقية بكود معيّن (0314): الإعداد يُحفظ بمعرّف الطريقة لا
    /// بالكود وحده — الكود 'DEFAULT' يتكرر بين الخزائن.</summary>
    private async Task<Guid> EnsureMethodAsync(Guid branch, string code)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var existing = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT m.id FROM treasury_methods m JOIN treasuries t ON t.id = m.treasury_id " +
            "WHERE m.code = @code AND t.is_active LIMIT 1", new { code }));
        if (existing is { } found) return found;

        var accountId = Guid.CreateVersion7();
        var treasuryId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO accounts (id, code, name_ar, path, account_type)
            VALUES (@accountId, @accountCode, 'حساب اختبار طرق السداد',
                    '/' || @accountCode || '/', 'asset_current');
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@treasuryId, @branch, @treasuryCode, 'خزينة اختبار طرق السداد',
                    'cash', @accountId);
            INSERT INTO treasury_methods (treasury_id, code, name_ar, method_type)
            VALUES (@treasuryId, @code, 'طريقة اختبار', 'cash');
            """, new
        {
            accountId, accountCode = "PSA-" + Guid.NewGuid().ToString("N")[..8],
            treasuryId, treasuryCode = "PST-" + Guid.NewGuid().ToString("N")[..8],
            branch, code
        });
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT id FROM treasury_methods WHERE treasury_id = @treasuryId AND code = @code",
            new { treasuryId, code }));
    }

    private async Task<PayrollPaymentSettingsService> SettingsServiceAsync()
    {
        var actor = await _db.AdminActorAsync();
        return new PayrollPaymentSettingsService(Foundation,
            new TreasuryRepository(_db.Factory), _db.Permissions(),
            new PayrollAuditWriter(new AuditService(_db.AuditRepo)),
            new PayrollConfigurationValidationService());
    }

    private PayrollPaymentPlanService PlanService() =>
        new(Validation, Runs, _db.Permissions(),
            new PayrollAuditWriter(new AuditService(_db.AuditRepo)), Foundation);

    private PayrollReportingService Reporting() =>
        new(new PayrollReportingRepository(_db.Factory), Runs,
            new PayrollStatutoryRepository(_db.Factory), Validation, null, null, Foundation);

    private async Task<Guid> CreateEmployeeAsync(string code, Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        { Code = code, NameAr = code, BranchId = branch }, actor.UserId);
        return id;
    }

    private async Task<Guid> CreateRunAsync(Guid branch, decimal net, params Guid[] employees)
    {
        var runId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from,
                variables_to, expected_payment_date)
            VALUES (@runId, 'draft', current_date, current_date, current_date, current_date,
                    current_date)
            """, new { runId });
        if (branch != Guid.Empty)
            await connection.ExecuteAsync(
                "UPDATE payroll_runs SET branch_id = @branch WHERE id = @runId",
                new { branch, runId });
        foreach (var employeeId in employees)
            await connection.ExecuteAsync("""
                INSERT INTO payroll_results (id, payroll_run_id, employee_id, currency_code,
                    gross_amount, deductions_amount, net_amount, calculation_version)
                VALUES (@id, @runId, @employeeId, 'EGP', @net, 0, @net, 'v1')
                """, new { id = Guid.CreateVersion7(), runId, employeeId, net });
        return runId;
    }

    [Fact]
    public async Task Payment_setting_rejects_mixed_values_and_overlapping_periods()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("PS-B-1", "فرع إعدادات السداد");
        var employeeId = await CreateEmployeeAsync("PS-E-1", branch);
        var service = await SettingsServiceAsync();
        var cashMethod = await EnsureMethodAsync(branch, "CASH");

        var mixed = await Assert.ThrowsAsync<ValidationAppException>(() => service.SaveAsync(actor,
            new PayrollPaymentSetting
            {
                EmployeeId = employeeId, PaymentMethodCode = "CASH",
                TreasuryMethodId = cashMethod, Amount = 100, Percentage = 50,
                EffectiveFrom = DateOnly.FromDateTime(DateTime.Today)
            }));
        Assert.Equal("validation.payroll_payment_setting_value", mixed.Code);

        await service.SaveAsync(actor, new PayrollPaymentSetting
        {
            EmployeeId = employeeId, PaymentMethodCode = "CASH", TreasuryMethodId = cashMethod,
            Amount = 100,
            AccountReference = "ACC-1", EffectiveFrom = DateOnly.FromDateTime(DateTime.Today)
        });
        var overlap = await Assert.ThrowsAsync<ValidationAppException>(() => service.SaveAsync(actor,
            new PayrollPaymentSetting
            {
                EmployeeId = employeeId, PaymentMethodCode = "CASH",
                TreasuryMethodId = cashMethod, Amount = 50,
                EffectiveFrom = DateOnly.FromDateTime(DateTime.Today)
            }));
        Assert.Equal("validation.payroll_payment_setting_overlap", overlap.Code);

        var rows = await service.ListAsync(actor, employeeId);
        Assert.Single(rows);
        Assert.Equal("ACC-1", rows[0].AccountReference);

        await service.DeleteAsync(actor, rows[0].Id);
        Assert.Empty(await service.ListAsync(actor, employeeId));
    }

    [Fact]
    public async Task Auto_fill_builds_plan_lines_and_reports_employees_whose_total_differs()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("PS-B-2", "فرع تعبئة الخطة");
        var exact = await CreateEmployeeAsync("PS-E-2A", branch);
        var partial = await CreateEmployeeAsync("PS-E-2B", branch);
        var noSettings = await CreateEmployeeAsync("PS-E-2C", branch);
        var service = await SettingsServiceAsync();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var bankMethod = await EnsureMethodAsync(branch, "BANK");

        await service.SaveAsync(actor, new PayrollPaymentSetting
        {
            EmployeeId = exact, PaymentMethodCode = "BANK", TreasuryMethodId = bankMethod,
            Amount = 1000, AccountReference = "01001234567", EffectiveFrom = today
        });
        await service.SaveAsync(actor, new PayrollPaymentSetting
        {
            EmployeeId = partial, PaymentMethodCode = "BANK", TreasuryMethodId = bankMethod,
            Amount = 400, EffectiveFrom = today
        });
        var runId = await CreateRunAsync(branch, 1000, exact, partial, noSettings);

        var result = await PlanService().AutoFillAsync(actor, runId);

        Assert.Equal(1, result.FilledEmployees);
        Assert.Equal(1, result.LinesAdded);
        Assert.Equal(1, result.SkippedNoSettings);
        var mismatch = Assert.Single(result.Mismatches);
        Assert.Equal(600m, mismatch.Difference);

        var lines = await Validation.ListPlanLinesAsync(runId);
        var line = Assert.Single(lines);
        Assert.Equal(exact, line.EmployeeId);
        Assert.Equal("BANK", line.MethodCode);
        Assert.Equal(1000m, line.Amount);
        Assert.Equal(0m, line.TransferFee);
        // رقم الحساب/المحفظة من ملف الموظف يظهر في سطر الخطة (0376).
        Assert.Equal("01001234567", line.AccountReference);

        // تعديل مباشر استثناءً لهذه الدورة: خزينة نقدية بدل البنك،
        // وإعدادات ملف الموظف لا تتغير فتعود طريقته الشهر التالي.
        var cashMethod = await EnsureMethodAsync(branch, "CASH");
        line.MethodCode = "CASH"; line.TreasuryMethodId = cashMethod;
        line.AccountReference = null;
        await PlanService().SaveAsync(line, actor);
        var edited = Assert.Single(await Validation.ListPlanLinesAsync(runId));
        Assert.Equal(line.Id, edited.Id);
        Assert.Equal("CASH", edited.MethodCode);
        Assert.Null(edited.AccountReference);
        var settings = await service.ListAsync(actor, exact);
        Assert.Equal("BANK", Assert.Single(settings).PaymentMethodCode);
        Assert.Equal("01001234567", settings[0].AccountReference);

        // التشغيل مرة أخرى لا يضيف سطورًا لمن له خطة بالفعل.
        var second = await PlanService().AutoFillAsync(actor, runId);
        Assert.Equal(0, second.LinesAdded);
        Assert.Equal(1, second.SkippedAlreadyPlanned);
    }

    [Fact]
    public async Task Bank_file_appends_account_reference_and_method_columns()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("PS-B-3", "فرع ملف البنك");
        var employeeId = await CreateEmployeeAsync("PS-E-3", branch);
        var service = await SettingsServiceAsync();
        var bankMethod = await EnsureMethodAsync(branch, "BANK");
        await service.SaveAsync(actor, new PayrollPaymentSetting
        {
            EmployeeId = employeeId, PaymentMethodCode = "BANK", TreasuryMethodId = bankMethod,
            Amount = 1500,
            AccountReference = "EG-0012345", EffectiveFrom = DateOnly.FromDateTime(DateTime.Today)
        });
        var runId = await CreateRunAsync(branch, 1500, employeeId);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE payroll_runs SET status = 'posted' WHERE id = @runId", new { runId });

        var csv = await Reporting().ExportBankFileCsvAsync(runId);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("EmployeeCode,EmployeeName,Amount,Currency,Reference,Purpose,"
            + "AccountReference,PaymentMethod", lines[0]);
        Assert.Contains("EG-0012345", lines[1]);
        Assert.Contains("PS-E-3", lines[1]);
    }

    [Fact]
    public async Task Payment_method_report_groups_payments_by_method_and_branch()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("PS-B-4", "فرع تقرير الطرق");
        var employeeId = await CreateEmployeeAsync("PS-E-4", branch);
        var runId = await CreateRunAsync(branch, 1000, employeeId);
        await using (var connection = await _db.Factory.OpenAsync())
        {
            foreach (var (amount, key) in new[] { (300m, "K1"), (200m, "K2") })
                await connection.ExecuteAsync("""
                    INSERT INTO payroll_payments (id, payroll_run_id, employee_id,
                        payment_method_code, amount, currency_code, status, idempotency_key,
                        paid_at, transfer_fee)
                    VALUES (@id, @runId, @employeeId, 'BANK', @amount, 'EGP', 'paid', @key,
                            now(), 5)
                    """, new { id = Guid.CreateVersion7(), runId, employeeId, amount, key });
        }

        var report = await Reporting().PaymentMethodSummaryAsync(actor, branch,
            DateOnly.FromDateTime(DateTime.Today), DateOnly.FromDateTime(DateTime.Today));

        var row = Assert.Single(report.Rows);
        Assert.Equal("BANK", row.MethodCode);
        Assert.Equal(2, row.PaymentsCount);
        Assert.Equal(500m, row.TotalAmount);
        Assert.Equal(10m, row.TotalFees);
        Assert.Equal(500m, report.TotalAmount);
        Assert.Contains("TOTAL", report.ToCsv());
    }
}
