using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Migrations;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// فيكستشر خاص باختبارات المزودين: قاعدة نظيفة ببناء من مرحلتين (نمط
/// Cleanup0256Tests) لأن TestDb يفشل على مخطط نظيف — المرحلة 1 تطبّق
/// الميجريشنات حتى تقف عند 0239، ثم يُزرع حساب payroll_payable الافتراضي
/// (المتطلب المسبق الموثق في رسالة 0239 نفسها)، ثم تُستأنف المرحلة 2، ثم بذر المدير.
/// القيد مسبق ومستقل عن بنود المزودين (0239/0240 من الإصلاح 1).
/// </summary>
public sealed class PayrollDataProviderFixture
{
    public DatabaseOptions Options { get; }
    public NpgsqlConnectionFactory Factory { get; }

    public PayrollDataProviderFixture()
    {
        Options = new DatabaseOptions
        {
            ConnectionString = TestDb.AdminConnection,
            MigrationConnectionString = TestDb.AdminConnection,
            QaConnectionString = TestDb.AdminConnection,
            AutoMigrate = false
        };
        Reset();
        Factory = new NpgsqlConnectionFactory(Options);
        new MigrationRunner(Options).Run();
        SeedPayrollPayableDefault().GetAwaiter().GetResult();
        var phase2 = new MigrationRunner(Options).Run();
        if (!phase2.Success)
            throw new InvalidOperationException("Provider fixture migrations failed: " + phase2.Error);
        Seed().GetAwaiter().GetResult();
    }

    private void Reset()
    {
        using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        connection.Open();
        connection.Execute("DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
    }

    private async Task SeedPayrollPayableDefault()
    {
        await using var connection = await Factory.OpenAsync();
        var accountId = Guid.CreateVersion7();
        await connection.ExecuteAsync(
            "INSERT INTO accounts (id, code, name_ar, path, account_type) " +
            "VALUES (@id, '9999', 'حساب اختبار للترحيل', '/9999/', 'liability_payable'); " +
            "INSERT INTO posting_defaults (setting_key, account_id) VALUES ('payroll_payable', @id) " +
            "ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id;",
            new { id = accountId });
    }

    private async Task Seed()
    {
        var seeder = new DataSeeder(new SettingsRepository(Factory), new UserRepository(Factory),
            new PasswordHasher(), new BootstrapOptions { SuperAdminPassword = TestDb.AdminPassword },
            NullLogger<DataSeeder>.Instance);
        await seeder.SeedAsync();
    }

    public SettingsRepository SettingsRepo => new(Factory);
    public UserRepository UserRepo => new(Factory);
    public BranchRepository BranchRepo => new(Factory);
    public WarehouseRepository WarehouseRepo => new(Factory);
    public UnitRepository UnitRepo => new(Factory);
    public ItemRepository ItemRepo => new(Factory);
    public PartnerRepository PartnerRepo => new(Factory);
    public EmployeeRepository EmployeeRepo => new(Factory);

    public async Task<ActorContext> AdminActorAsync()
    {
        var admin = await UserRepo.GetAuthByUsernameAsync("admin")
                    ?? throw new InvalidOperationException("Seed admin missing");
        return new ActorContext
        {
            UserId = admin.Id, Username = admin.Username, Name = admin.Name,
            IsAdmin = true, IsSuperAdmin = true, Language = "ar",
            AllowedBranchIds = Array.Empty<Guid>(), TraceId = "test-trace"
        };
    }

    public async Task<Guid> CreateBranchAsync(string code, string nameAr)
    {
        var branch = await BranchRepo.CreateAsync(new BranchInput { Code = code, NameAr = nameAr });
        return branch.Id;
    }

    public async Task<Guid> CreateWarehouseAsync(string code, string nameAr, params Guid[] branchIds)
    {
        var warehouse = await WarehouseRepo.CreateAsync(new WarehouseInput
        {
            Code = code, NameAr = nameAr, BranchIds = branchIds.ToList()
        });
        return warehouse.Id;
    }

    public async Task<Item> CreateItemAsync(string code, string nameAr)
    {
        var unit = await UnitRepo.CreateAsync(new UnitInput
        {
            Code = "U" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
            NameAr = "وحدة " + nameAr
        });
        return await ItemRepo.CreateAsync(new ItemInput
        {
            Code = code,
            NameAr = nameAr,
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
    }
}

/// <summary>
/// هارنس مزودي بيانات المرتبات على ubp_test نظيفة (TestDb يعيد بناء المخطط
/// ويشغّل كل الميجريشنات): قراءة الحجوزات/التنفيذ/السطور/العدّاد، منع الدورة
/// عند مزود مجهول، عمولة من متغير مزود، اللقطات والتوزيعات، وانحدار المسارات القائمة.
/// ملاحظة: المصادر عامة على قاعدة الاختبار — كل اختبار ينشئ مصادره بأكواد
/// فريدة ويعطّلها في finally حتى لا تحجب اختباراً آخر (مزود مكرر = مانع).
/// </summary>
public sealed partial class PayrollDataProviderTests : IClassFixture<PayrollDataProviderFixture>
{
    private readonly PayrollDataProviderFixture _db;

    public PayrollDataProviderTests(PayrollDataProviderFixture db) => _db = db;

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

    private PayrollRunCalculationService RunService() => new(
        RunRepo(), FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), EmployeeRepo(), Calculator(),
        new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
        new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService(), Settings());

    private PayrollNetCalculationService NetService() => new(
        FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(),
        new PayrollOpeningBalanceRepository(_db.Factory), RunRepo(), EmployeeRepo(),
        Calculator(), new PayrollSimulationRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService(), Settings());

    // خضوع الشركة للضريبة/التأمينات/الصحة (0268): الخدمات تقرأ الإعداد الحقيقي من القاعدة.
    private SettingsService Settings() => new(new SettingsRepository(_db.Factory),
        new AuditRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _cache), _cache);
    private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());

    private async Task<Guid> CreateEmployeeAsync(string tag, Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = "PDP-" + tag, NameAr = "موظف مزود " + tag, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        return id;
    }

    private async Task ApproveEmployeeAsync(Guid employeeId, decimal gross)
    {
        var actor = await _db.AdminActorAsync();
        await FoundationRepo().SaveProfileAsync(employeeId, new PayrollEmployeeProfileInput
        {
            Status = PayrollEmployeeStatuses.Approved
        });
        await FoundationRepo().AddContractAsync(new PayrollEmployeeContract
        {
            Id = Guid.CreateVersion7(), EmployeeId = employeeId,
            EffectiveFrom = new DateOnly(2025, 1, 1), CurrencyCode = "EGP",
            GrossSalary = gross, InsurableSalary = gross, IsApproved = true
        }, actor.UserId);
        // بند الراتب الأساسي: الحساب يبني بنود الموظف من payroll_employee_items (تفعيل +
        // قيمة يدوية) لا من العقد — فالاختبار يزرع الصف كما تفعل شاشة بنود الموظف.
        await ActivateEmployeeItemAsync(employeeId, "BASIC_SALARY", gross);
    }

    private async Task<Guid> CreateRunAsync(Guid branch)
    {
        var actor = await _db.AdminActorAsync();
        return await RunRepo().CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);
    }

    private async Task<string> CreateSourceAsync(string code, string provider,
        string aggregation = "sum", bool includeCancelled = false)
    {
        await ConfigRepo().CreateDataSourceAsync(new PayrollDataSource
        {
            Id = Guid.NewGuid(), Code = code, NameAr = "مصدر اختبار " + code,
            ProviderCode = provider, AggregationCode = aggregation,
            IncludeCancelled = includeCancelled, IsActive = true
        });
        return code;
    }

    private async Task DeactivateSourceAsync(string code)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE payroll_data_sources SET is_active = false WHERE code = @code",
            new { code });
    }

    private async Task<Guid> CreateCustomerAsync(string tag)
    {
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "PDP-C-" + tag, NameAr = "عميل مزود " + tag });
        return customer.Id;
    }

    private async Task<Guid> SeedBookingAsync(Guid branch, Guid customerId, Guid employeeId,
        decimal total, DateOnly date, string status = "confirmed")
    {
        var id = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount)
            VALUES (@id, @branch, @date, @status, @customerId, @employeeId, @total)
            """, new { id, branch, date, status, customerId, employeeId, total });
        return id;
    }

    private async Task<Guid> SeedBookingLineAsync(Guid bookingId, Guid employeeId, decimal total,
        string operationType = "normal")
    {
        var item = await _db.CreateItemAsync("PDP-IT-" + Guid.NewGuid().ToString("N")[..8], "صنف مزود");
        var warehouse = await _db.CreateWarehouseAsync(
            "PDP-W-" + Guid.NewGuid().ToString("N")[..8], "مخزن مزود");
        var id = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id, warehouse_id,
                quantity, unit_price, net_amount, tax_amount, total_amount,
                operation_type, employee_id)
            VALUES (@id, @bookingId, 1, @itemId, @unitId, @warehouseId,
                1, @total, @total, 0, @total, @operationType, @employeeId)
            """, new
        {
            id, bookingId, itemId = item.Id, unitId = item.BaseUnitId, warehouseId = warehouse,
            total, operationType, employeeId
        });
        return id;
    }

}
