using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// معرّف طريقة السداد (0314): كل خزينة لها طريقة افتراضية بكود 'DEFAULT'، فالكود وحده
/// لا يميّز بينها — كان الاختيار يعرض «فورى» ويُصرف من أول خزينة. الآن الاختيار
/// والحفظ والصرف بالمعرّف، والكود يبقى للتوافق والمسار القديم.
/// </summary>
public sealed class PayrollPaymentMethodIdTests : IClassFixture<PayrollNegativeNetFixture>
{
    private readonly PayrollNegativeNetFixture _db;

    public PayrollPaymentMethodIdTests(PayrollNegativeNetFixture db) => _db = db;

    private TreasuryRepository Treasuries() => new(_db.Factory);
    private PayrollPaymentPostingRepository PaymentPosting() =>
        new(_db.Factory);

    private async Task<Guid> AccountAsync(string code)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO accounts (id, code, name_ar, path, account_type)
            VALUES (@id, @code, @name, '/' || @code || '/', 'asset_current')
            ON CONFLICT DO NOTHING
            """, new { id, code, name = "حساب اختبار " + code });
        return id;
    }

    private async Task<Guid> CreateTreasuryAsync(Guid branch, string code, string nameAr,
        string treasuryType)
    {
        var accountId = await AccountAsync("T" + code);
        var actor = await _db.AdminActorAsync();
        return await Treasuries().CreateTreasuryAsync(Guid.CreateVersion7(), new TreasuryInput
        {
            BranchId = branch, Code = code, NameAr = nameAr, TreasuryType = treasuryType,
            AccountId = accountId
        }, actor.UserId);
    }

    private async Task<Guid> DefaultMethodIdAsync(Guid treasuryId)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(
            "SELECT id FROM treasury_methods WHERE treasury_id = @treasuryId AND code = 'DEFAULT'",
            new { treasuryId });
    }

    private PayrollPaymentSettingsService Settings() => new(
        new PayrollFoundationRepository(_db.Factory), Treasuries(),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        new PayrollConfigurationValidationService());

    private async Task<Guid> EmployeeAsync(string code, Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = code, NameAr = "موظف طريقة سداد " + code, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        return id;
    }

    [Fact]
    public async Task Default_methods_of_two_treasuries_resolve_by_id_not_code()
    {
        var branch = await _db.CreateBranchAsync("PMID-B1", "فرع طرق السداد");
        var cash = await CreateTreasuryAsync(branch, "PMID-CASH", "خزينة نقدي", TreasuryTypes.Cash);
        var wallet = await CreateTreasuryAsync(branch, "PMID-WALLET", "محفظة انستاباي",
            TreasuryTypes.Wallet);
        var cashMethod = await DefaultMethodIdAsync(cash);
        var walletMethod = await DefaultMethodIdAsync(wallet);

        // الكودان متطابقان — هذا أصل العيب.
        var byId = await PaymentPosting().GetBranchMethodAsync(branch, walletMethod);
        Assert.NotNull(byId);
        Assert.Equal(wallet, byId!.TreasuryId);
        Assert.Equal("DEFAULT", byId.Code);

        // بالكود (المسار القديم/الدفعات القديمة) يبقى يحلّ كما كان: أول خزينة في الترتيب.
        var byCode = await PaymentPosting().GetBranchMethodAsync(branch, "DEFAULT");
        Assert.NotNull(byCode);
        Assert.NotEqual(cashMethod, walletMethod);
        Assert.Equal(cash, byCode!.TreasuryId);
    }

    [Fact]
    public async Task Saving_settings_without_a_method_id_is_rejected()
    {
        var branch = await _db.CreateBranchAsync("PMID-B2", "فرع منع الحفظ");
        var employeeId = await EmployeeAsync("PMID-E2", branch);

        var actor = await _db.AdminActorAsync();
        var error = await Assert.ThrowsAsync<ValidationAppException>(() => Settings().SaveAsync(
            actor, new PayrollPaymentSetting
            {
                EmployeeId = employeeId, PaymentMethodCode = "DEFAULT",
                Amount = 1000m, EffectiveFrom = new DateOnly(2026, 1, 1)
            }));
        Assert.Equal("validation.payroll_payment_method_required", error.Code);
    }

    [Fact]
    public async Task Chosen_method_is_stored_with_its_id_and_kept_on_the_plan_line()
    {
        var branch = await _db.CreateBranchAsync("PMID-B3", "فرع الاختيار");
        await CreateTreasuryAsync(branch, "PMID-C1", "خزينة نقدي", TreasuryTypes.Cash);
        var wallet = await CreateTreasuryAsync(branch, "PMID-C2", "محفظة انستاباي",
            TreasuryTypes.Wallet);
        var walletMethod = await DefaultMethodIdAsync(wallet);
        var employeeId = await EmployeeAsync("PMID-E3", branch);
        var actor = await _db.AdminActorAsync();

        var id = await Settings().SaveAsync(actor, new PayrollPaymentSetting
        {
            EmployeeId = employeeId, TreasuryMethodId = walletMethod,
            Amount = 1000m, EffectiveFrom = new DateOnly(2026, 1, 1)
        });

        var saved = Assert.Single(await new PayrollFoundationRepository(_db.Factory)
            .ListAllPaymentSettingsAsync(employeeId));
        Assert.Equal(id, saved.Id);
        Assert.Equal(walletMethod, saved.TreasuryMethodId);
        // الكود مشتق من الطريقة المختارة ويُخزَّن معها للتوافق والتقارير.
        Assert.Equal("DEFAULT", saved.PaymentMethodCode);

        // سطر خطة السداد يحمل المعرّف نفسه فيُصرف على خزينة انستاباي لا أول خزينة.
        var runRepo = new PayrollRunRepository(_db.Factory);
        var runId = await runRepo.CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);
        var plans = new PayrollValidationRepository(_db.Factory);
        await plans.SavePlanLineAsync(new PayrollPaymentPlanLine
        {
            PayrollRunId = runId, EmployeeId = employeeId, TreasuryMethodId = walletMethod,
            MethodCode = "DEFAULT", Amount = 1000m
        }, actor.UserId);
        var line = Assert.Single(await plans.ListPlanLinesAsync(runId));
        Assert.Equal(walletMethod, line.TreasuryMethodId);

        var resolved = await PaymentPosting().GetBranchMethodAsync(branch, line.TreasuryMethodId!.Value);
        Assert.Equal(wallet, resolved!.TreasuryId);
    }
}
