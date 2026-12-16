using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 4 من توصيات مراجعة المرتبات — إلغاء التسوية النهائية: زر بصلاحية
/// إلغاء مستقلة (CANCEL على شاشة التسوية النهائية) وحالات صحيحة وتدقيق،
/// بلا حذف فعلي وبلا ازدواج عند إعادة المحاولة.
/// </summary>
public sealed class PayrollFinalSettlementCancelDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollFinalSettlementCancelDbTests(TestDb db) => _db = db;

    private PayrollConfigurationRepository ConfigRepo() => new(_db.Factory);
    private PayrollFoundationRepository FoundationRepo() => new(_db.Factory);
    private EmployeeRepository EmployeeRepo() => new(_db.Factory);
    private PayrollRunRepository RunRepo() => new(_db.Factory);
    private PayrollOperationsRepository OpsRepo() => new(_db.Factory);
    private PayrollStatutoryRepository StatutoryRepo() => new(_db.Factory);

    private static PayrollEmployeeCalculator Calculator() => new(
        new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(), new PayrollFormulaService()),
        new PayrollCalculationEngines(), new PayrollExpressionEvaluator());

    private PayrollDataProviderService ProviderService() => new(
        new IPayrollDataProvider[]
        {
            new BookingsPayrollDataProvider(_db.Factory),
            new BookingLinesPayrollDataProvider(_db.Factory),
            new ExecutionPayrollDataProvider(_db.Factory),
            new MeterAdjustmentPayrollDataProvider(_db.Factory)
        },
        ConfigRepo());

    private SettingsService Settings() => new(new SettingsRepository(_db.Factory),
        new AuditRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Cache);

    private PayrollNetCalculationService NetService() => new(
        FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), RunRepo(), EmployeeRepo(),
        Calculator(), new PayrollSimulationRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService(), Settings());

    private PayrollSettlementService SettlementService() => new(
        NetService(), OpsRepo(), new PayrollSettlementRepository(_db.Factory), StatutoryRepo(),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        RunRepo(), EmployeeRepo(), FoundationRepo(),
        new AccountingSettingsRepository(_db.Factory), new JournalRepository(_db.Factory),
        new JournalEntryRepository(_db.Factory), new JournalPostingRepository(_db.Factory),
        new EmployeeAdvanceRepository(_db.Factory),
        new PayrollPaymentPostingRepository(_db.Factory), new TreasuryRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Factory,
        ConfigRepo());

    private async Task<Guid> CreateEmployeeAsync(string tag, Guid branch, bool active = true)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = "FSC-" + tag, NameAr = "موظف إلغاء تسوية " + tag, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = active
        }, actor.UserId);
        return id;
    }

    private async Task<Guid> InsertSettlementAsync(Guid employeeId, string status,
        bool paid = false)
    {
        var actor = await _db.AdminActorAsync();
        var companyId = await StatutoryRepo().GetCompanyIdAsync();
        var settlementId = Guid.CreateVersion7();
        var termination = new DateOnly(2026, 1, 31);
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_final_settlements
                (id, company_id, employee_id, termination_date, settlement_date, status,
                 settlement_type, total_entitlements, total_deductions, net_settlement,
                 gratuity_amount, leave_payment, net_salary, includes_month_net,
                 prev_profile_status, prev_employee_active,
                 approved_by, approved_at, paid_at, created_by)
            VALUES (@settlementId, @companyId, @employeeId, @termination, @termination,
                    @status, 'END_OF_SERVICE', 6500, 0, 6500, 500, 1000, 5000, false,
                    'approved', true,
                    CASE WHEN @status = 'approved' THEN @userId END,
                    CASE WHEN @status = 'approved' THEN now() END,
                    CASE WHEN @paid THEN now() END,
                    @userId)
            """, new
        {
            settlementId, companyId, employeeId, termination, status, paid,
            userId = actor.UserId
        });
        return settlementId;
    }

    private async Task<T> ScalarAsync<T>(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return (await connection.ExecuteScalarAsync<T>(sql, parameters))!;
    }

    private Task<int> CancelAuditCountAsync(Guid settlementId) => ScalarAsync<int>("""
        SELECT count(*)::int FROM audit_log
        WHERE table_name = 'payroll_final_settlements'
          AND record_id = @settlementId::text
          AND new_data::text LIKE '%CANCEL%'
        """, new { settlementId });

    [Fact]
    public void CancelActionIsRegisteredOnFinalSettlementScreen()
    {
        var screen = Assert.Single(AppRegistry.Screens,
            s => s.Code == ScreenCodes.PayrollFinalSettlement);
        Assert.Contains(screen.Actions, a => a.Code == ActionCodes.CancelEntry);
    }

    [Fact]
    public async Task CalculatedSettlementCancelsWithoutTouchingEmployeeOrDeletingRow()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FSC-C1", "فرع إلغاء محسوبة");
        var employeeId = await CreateEmployeeAsync("C1", branch);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "INSERT INTO payroll_employee_profiles (employee_id, status) VALUES (@employeeId, 'approved')",
                new { employeeId });
        var settlementId = await InsertSettlementAsync(employeeId, "calculated");

        await SettlementService().CancelSettlementAsync(settlementId, actor, "حُسبت بالخطأ");

        var detail = await SettlementService().GetAsync(settlementId);
        Assert.NotNull(detail);
        Assert.Equal("cancelled", detail!.Status);
        Assert.NotNull(detail.CancelledAt);
        Assert.Equal(actor.UserId, detail.CancelledBy);
        Assert.Equal("حُسبت بالخطأ", detail.CancelNote);
        // تبقى ظاهرة في السجل — لا حذف فعلي.
        Assert.Contains(await SettlementService().ListAsync(employeeId),
            s => s.Id == settlementId && s.Status == "cancelled" && s.CancelledAt is not null);
        // الموظف لم يُمس: لم يقع إنهاء خدمة أصلاً قبل الاعتماد.
        Assert.Equal("approved", await ScalarAsync<string>(
            "SELECT status FROM payroll_employee_profiles WHERE employee_id = @employeeId",
            new { employeeId }));
        Assert.True(await ScalarAsync<bool>(
            "SELECT is_active FROM employees WHERE id = @employeeId", new { employeeId }));
        Assert.Equal(1, await CancelAuditCountAsync(settlementId));

        // إعادة المحاولة: رفض صريح بلا أثر ثانٍ ولا تدقيق مكرر.
        var retry = await Assert.ThrowsAsync<ValidationAppException>(() =>
            SettlementService().CancelSettlementAsync(settlementId, actor, "مرة أخرى"));
        Assert.Equal("validation.payroll_settlement_cancel_invalid", retry.Code);
        Assert.Equal(1, await CancelAuditCountAsync(settlementId));
    }

    [Fact]
    public async Task ApprovedUnpaidSettlementCancelsAndRestoresEmployee()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FSC-A1", "فرع إلغاء معتمدة");
        var employeeId = await CreateEmployeeAsync("A1", branch, active: false);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync("""
                INSERT INTO payroll_employee_profiles (employee_id, status, service_end_date)
                VALUES (@employeeId, 'terminated', DATE '2026-01-31')
                """, new { employeeId });
        var settlementId = await InsertSettlementAsync(employeeId, "approved");

        await SettlementService().CancelSettlementAsync(settlementId, actor, "تراجع عن الإنهاء");

        var detail = await SettlementService().GetAsync(settlementId);
        Assert.Equal("cancelled", detail!.Status);
        Assert.Equal(actor.UserId, detail.CancelledBy);
        Assert.Equal("تراجع عن الإنهاء", detail.CancelNote);
        // الموظف عاد لحالته قبل الإنهاء المخزّنة وقت الاعتماد.
        Assert.Equal("approved", await ScalarAsync<string>(
            "SELECT status FROM payroll_employee_profiles WHERE employee_id = @employeeId",
            new { employeeId }));
        Assert.Null(await ScalarAsync<DateTime?>(
            "SELECT service_end_date FROM payroll_employee_profiles WHERE employee_id = @employeeId",
            new { employeeId }));
        Assert.True(await ScalarAsync<bool>(
            "SELECT is_active FROM employees WHERE id = @employeeId", new { employeeId }));
        Assert.Equal(1, await CancelAuditCountAsync(settlementId));
    }

    [Fact]
    public async Task PaidSettlementCannotBeCancelled()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("FSC-P1", "فرع إلغاء مصروفة");
        var employeeId = await CreateEmployeeAsync("P1", branch, active: false);
        var settlementId = await InsertSettlementAsync(employeeId, "approved", paid: true);

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            SettlementService().CancelSettlementAsync(settlementId, actor, "محاولة"));
        Assert.Equal("validation.payroll_settlement_already_paid", error.Code);
        Assert.Equal("approved", await ScalarAsync<string>(
            "SELECT status FROM payroll_final_settlements WHERE id = @settlementId",
            new { settlementId }));
        Assert.Equal(0, await CancelAuditCountAsync(settlementId));
    }

    [Fact]
    public async Task CancelRequiresCancelPermissionNotApprove()
    {
        var branch = await _db.CreateBranchAsync("FSC-X1", "فرع صلاحية الإلغاء");
        var employeeId = await CreateEmployeeAsync("X1", branch);
        var settlementId = await InsertSettlementAsync(employeeId, "calculated");

        // صلاحية الاعتماد وحدها لا تكفي للإلغاء.
        var approver = await GrantedActorAsync(branch, "APPR", ActionCodes.Approve);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            SettlementService().CancelSettlementAsync(settlementId, approver, "بلا صلاحية إلغاء"));
        Assert.Equal("calculated", await ScalarAsync<string>(
            "SELECT status FROM payroll_final_settlements WHERE id = @settlementId",
            new { settlementId }));

        // صلاحية الإلغاء وحدها تكفي.
        var canceller = await GrantedActorAsync(branch, "CANC", ActionCodes.CancelEntry);
        await SettlementService().CancelSettlementAsync(settlementId, canceller, "بصلاحية الإلغاء");
        Assert.Equal("cancelled", await ScalarAsync<string>(
            "SELECT status FROM payroll_final_settlements WHERE id = @settlementId",
            new { settlementId }));
    }

    private async Task<ActorContext> GrantedActorAsync(Guid branch, string suffix, string action)
    {
        var userId = await _db.CreateUserAsync("fsc-" + suffix.ToLowerInvariant(),
            "Test-User!2026", new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "FSC-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        await connection.ExecuteAsync("""
            INSERT INTO role_permissions (role_id, screen_code, action_code, is_allowed, scope)
            VALUES (@roleId, @screen, @action, true, 1)
            """, new { roleId, screen = ScreenCodes.PayrollFinalSettlement, action });
        return new ActorContext
        {
            UserId = userId, Username = "fsc-" + suffix.ToLowerInvariant(),
            IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }
        };
    }
}
