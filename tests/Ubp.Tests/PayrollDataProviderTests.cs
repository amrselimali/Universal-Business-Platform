using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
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
public sealed class PayrollDataProviderTests : IClassFixture<PayrollDataProviderFixture>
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
        ProviderService());

    private PayrollNetCalculationService NetService() => new(
        FoundationRepo(), ConfigRepo(), OpsRepo(), StatutoryRepo(), RunRepo(), EmployeeRepo(),
        Calculator(), new PayrollSimulationRepository(_db.Factory), new PayrollPolicyResolver(),
        ProviderService());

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

    private async Task SeedExecutionAsync(Guid bookingId, Guid lineId, Guid employeeId,
        decimal net, decimal total, string status = "posted", bool isReversed = false)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var bookingBranch = await connection.ExecuteScalarAsync<Guid>(
            "SELECT branch_id FROM bookings WHERE id = @id", new { id = bookingId });
        var lineItem = await connection.QuerySingleAsync<(Guid ItemId, Guid UnitId)>(
            "SELECT item_id AS ItemId, unit_id AS UnitId FROM booking_lines WHERE id = @id",
            new { id = lineId });
        var executionId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date, booking_id, status, is_reversed)
            VALUES (@id, @branch, DATE '2026-01-10', @bookingId, @status, @isReversed)
            """, new { id = executionId, branch = bookingBranch, bookingId, status, isReversed });
        await connection.ExecuteAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id, item_id, unit_id,
                quantity, net_amount, total_amount, employee_id)
            VALUES (@id, @executionId, @lineId, @itemId, @unitId, 1, @net, @total, @employeeId)
            """, new
        {
            id = Guid.CreateVersion7(), executionId, lineId,
            itemId = lineItem.ItemId, unitId = lineItem.UnitId, net, total, employeeId
        });
    }

    private async Task SeedMeterAdjustmentAsync(Guid branch, Guid employeeId, decimal total)
    {
        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO asset_categories (id, code, name_ar)
            VALUES (@id, @code, 'فئة عدّاد اختبار')
            ON CONFLICT (code) DO NOTHING
            """, new { id = categoryId, code = "PDP-AC-" + Guid.NewGuid().ToString("N")[..8] });
        await connection.ExecuteAsync("""
            INSERT INTO fixed_assets (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered, meter_type)
            VALUES (@id, @code, 'أصل عدّاد اختبار', @categoryId, @branch, DATE '2025-01-01', 1000, true, 'UNITS')
            """, new
        {
            id = assetId, code = "PDP-FA-" + Guid.NewGuid().ToString("N")[..8],
            categoryId, branch
        });
        await connection.ExecuteAsync("""
            INSERT INTO asset_meter_adjustments
                (id, asset_id, adjusted_at, units, charge_type, employee_id, unit_price, total_amount)
            VALUES (@id, @assetId, TIMESTAMPTZ '2026-01-12 10:00:00+00', 10, 'EMPLOYEE', @employeeId, @unitPrice, @total)
            """, new { id = Guid.CreateVersion7(), assetId, employeeId, unitPrice = total / 10m, total });
    }

    private async Task SeedCommissionItemAsync(string itemCode, string formulaCode)
    {
        var itemId = await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.NewGuid(), Code = itemCode, NameAr = "عمولة بيع",
            CategoryCode = "earning", Nature = PayrollItemNatures.Addition,
            IsVariable = true, AffectsNetSalary = true
        });
        await ConfigRepo().CreateFormulaAsync(new PayrollFormula
        {
            Id = Guid.NewGuid(), Code = formulaCode, NameAr = "عمولة الحجوزات",
            Expression = "BOOKINGS_TOTAL * 0.1"
        });
        await ConfigRepo().AddItemVersionAsync(new PayrollItemVersion
        {
            Id = Guid.NewGuid(), PayrollItemId = itemId,
            EffectiveFrom = new DateOnly(2020, 1, 1),
            CalculationType = "formula", FormulaCode = formulaCode, IsApproved = true
        });
    }

    /// <summary>
    /// إيقاف بند العمولة بعد الاختبار: إصدار البند بتاريخ نهاية قبل فترة
    /// الاختبار + تعطيل الصيغة نفسها (مدقق المعادلات يتحقق من كل الصيغ
    /// النشطة بغض النظر عن سريان إصدار البند — فتعطيل الإصدار وحده لا يكفي:
    /// صيغة تشير إلى BOOKINGS_TOTAL بلا مصدر نشط تُسقط حساب كل موظف).
    /// </summary>
    private async Task DeactivateCommissionItemAsync(string formulaCode)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            UPDATE payroll_item_versions SET effective_to = DATE '2025-12-31'
            WHERE formula_code = @formulaCode;
            UPDATE payroll_formulas SET is_active = false WHERE code = @formulaCode;
            """, new { formulaCode });
    }

    /// <summary>
    /// بند راتب أساسي بصيغة BASE (إنتاجياً: القالب يزرعه يدوياً فيُضاف الأساسي
    /// كسطر BASIC احتياطياً فقط عند غياب أي استحقاق — ومع بند عمولة بصيغة
    /// يلزم أساسي بصيغة حتى يُجمع الراتب + العمولة؛ سلوك محرك قائم لم يُمسّ).
    /// </summary>
    private async Task SeedBasicSalaryItemAsync(string itemCode, string formulaCode)
    {
        var itemId = await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.NewGuid(), Code = itemCode, NameAr = "الراتب الأساسي",
            CategoryCode = "earning", Nature = PayrollItemNatures.Addition,
            IsVariable = false, AffectsNetSalary = true
        });
        await ConfigRepo().CreateFormulaAsync(new PayrollFormula
        {
            Id = Guid.NewGuid(), Code = formulaCode, NameAr = "الراتب الأساسي",
            Expression = "BASE"
        });
        await ConfigRepo().AddItemVersionAsync(new PayrollItemVersion
        {
            Id = Guid.NewGuid(), PayrollItemId = itemId,
            EffectiveFrom = new DateOnly(2020, 1, 1),
            CalculationType = "formula", FormulaCode = formulaCode, IsApproved = true
        });
    }

    [Fact]
    public async Task BookingsProviderReadsEmployeeTotalWithinPeriodAndBranch()
    {
        var branch = await _db.CreateBranchAsync("PDP-B1", "فرع مزود حجوزات");
        var otherBranch = await _db.CreateBranchAsync("PDP-B1X", "فرع آخر");
        var employeeId = await CreateEmployeeAsync("B1", branch);
        var customerId = await CreateCustomerAsync("B1");
        await SeedBookingAsync(branch, customerId, employeeId, 5000m, new DateOnly(2026, 1, 5));
        await SeedBookingAsync(branch, customerId, employeeId, 2000m, new DateOnly(2026, 1, 20));
        await SeedBookingAsync(branch, customerId, employeeId, 9999m, new DateOnly(2026, 2, 3));
        await SeedBookingAsync(otherBranch, customerId, employeeId, 7777m, new DateOnly(2026, 1, 7));
        await SeedBookingAsync(branch, customerId, employeeId, 1111m, new DateOnly(2026, 1, 9),
            status: "cancelled");

        var provider = new BookingsPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource { Code = "T1", ProviderCode = "bookings", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(7000m, total);

        var countSource = new PayrollDataSource
            { Code = "T1", ProviderCode = "bookings", AggregationCode = "count" };
        var count = await provider.ReadAsync(new PayrollProviderQuery(employeeId, branch,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), countSource));
        Assert.Equal(2m, count);

        var withCancelledSource = new PayrollDataSource
            { Code = "T1", ProviderCode = "bookings", AggregationCode = "sum", IncludeCancelled = true };
        var withCancelled = await provider.ReadAsync(new PayrollProviderQuery(employeeId, branch,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), withCancelledSource));
        Assert.Equal(8111m, withCancelled);
    }

    [Fact]
    public async Task ExecutionProviderReadsNetAndExcludesDraftCancelledAndReversed()
    {
        var branch = await _db.CreateBranchAsync("PDP-B2", "فرع مزود تنفيذ");
        var employeeId = await CreateEmployeeAsync("B2", branch);
        var customerId = await CreateCustomerAsync("B2");
        var bookingId = await SeedBookingAsync(branch, customerId, employeeId, 5000m,
            new DateOnly(2026, 1, 5));
        var lineId = await SeedBookingLineAsync(bookingId, employeeId, 5000m);
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 800m, total: 1000m);
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 50m, total: 60m,
            status: "draft");
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 70m, total: 80m,
            status: "cancelled");
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 90m, total: 100m,
            isReversed: true);

        var provider = new ExecutionPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource { Code = "T2", ProviderCode = "execution", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(800m, total);

        var withCancelledSource = new PayrollDataSource
            { Code = "T2", ProviderCode = "execution", AggregationCode = "sum", IncludeCancelled = true };
        var withCancelled = await provider.ReadAsync(new PayrollProviderQuery(employeeId, branch,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), withCancelledSource));
        Assert.Equal(870m, withCancelled);
    }

    [Fact]
    public async Task BookingLinesProviderReadsLineTotalAndRespectsParentCancellation()
    {
        var branch = await _db.CreateBranchAsync("PDP-B3", "فرع مزود سطور");
        var employeeId = await CreateEmployeeAsync("B3", branch);
        var customerId = await CreateCustomerAsync("B3");
        var bookingId = await SeedBookingAsync(branch, customerId, employeeId, 5000m,
            new DateOnly(2026, 1, 5));
        await SeedBookingLineAsync(bookingId, employeeId, 300m, operationType: "treatment");
        var cancelledId = await SeedBookingAsync(branch, customerId, employeeId, 400m,
            new DateOnly(2026, 1, 6), status: "cancelled");
        await SeedBookingLineAsync(cancelledId, employeeId, 400m);

        var provider = new BookingLinesPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource { Code = "T3", ProviderCode = "booking_lines", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(300m, total);
    }

    [Fact]
    public async Task MeterAdjustmentProviderReadsChargedTotal()
    {
        var branch = await _db.CreateBranchAsync("PDP-B4", "فرع مزود عدّاد");
        var employeeId = await CreateEmployeeAsync("B4", branch);
        await SeedMeterAdjustmentAsync(branch, employeeId, 250m);

        var provider = new MeterAdjustmentPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource
            { Code = "T4", ProviderCode = "meter_adjustments", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(250m, total);
    }

    [Fact]
    public async Task UnknownProviderBlocksRunWithNoteAndNoSilentZero()
    {
        var branch = await _db.CreateBranchAsync("PDP-B5", "فرع مزود مجهول");
        var employeeId = await CreateEmployeeAsync("B5", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var code = await CreateSourceAsync("PDP-SRC-UNKNOWN", "no_such_provider");
        try
        {
            var runId = await CreateRunAsync(branch);
            var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
                new[] { branch });
            Assert.Equal(PayrollRunStatuses.NeedsCorrection, summary.Status);
            Assert.Equal(0, summary.CalculatedCount);
            Assert.True(summary.BlockingIssueCount > 0);
            var issues = await RunRepo().ListIssuesAsync(runId);
            Assert.Contains(issues, i => i.Code ==
                PayrollDataProviderService.ProviderMissingCode);
            var results = await RunRepo().ListResultsAsync(runId);
            Assert.Empty(results);
        }
        finally
        {
            await DeactivateSourceAsync(code);
        }
    }

    [Fact]
    public async Task InactiveUnknownSourceIsSkippedSilently()
    {
        var branch = await _db.CreateBranchAsync("PDP-B6", "فرع مصدر معطل");
        var employeeId = await CreateEmployeeAsync("B6", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var code = await CreateSourceAsync("PDP-SRC-INACTIVE", "no_such_provider");
        await DeactivateSourceAsync(code);
        var runId = await CreateRunAsync(branch);
        var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
            new[] { branch });
        Assert.Equal(1, summary.CalculatedCount);
        Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);
    }

    [Fact]
    public async Task CommissionFormulaUsesBookingProviderValueAndSnapshotsAreWritten()
    {
        var branch = await _db.CreateBranchAsync("PDP-B7", "فرع عمولة مزود");
        var employeeId = await CreateEmployeeAsync("B7", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var customerId = await CreateCustomerAsync("B7");
        await SeedBookingAsync(branch, customerId, employeeId, 5000m, new DateOnly(2026, 1, 5));
        await SeedBasicSalaryItemAsync("BASIC_SALARY", "BASIC_F");
        await SeedCommissionItemAsync("SALES_COMMISSION", "SALES_COMM_F");
        var code = await CreateSourceAsync("PDP-SRC-COMM", "bookings");
        try
        {
            var runId = await CreateRunAsync(branch);
            var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
                new[] { branch });
            Assert.Equal(1, summary.CalculatedCount);
            Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);

            var results = await RunRepo().ListResultsAsync(runId);
            var result = Assert.Single(results);
            Assert.Equal(20500m, result.NetAmount);
            var details = await RunRepo().ListResultDetailsAsync(result.Id);
            Assert.Equal(500m, Assert.Single(details, d => d.ItemCode == "SALES_COMMISSION").Amount);

            var allocations = await ConfigRepo().ListSourceAllocationsAsync();
            var mine = Assert.Single(allocations, a => a.EmployeeId == employeeId);
            Assert.Equal("direct", mine.AllocationMethod);
            Assert.Equal(5000m, mine.SourceValue);
            Assert.Equal(5000m, mine.AllocatedValue);
            Assert.Null(mine.RuleVersion);

            // إعادة الحساب لا تكرر اللقطة ولا التوزيعات.
            var rerun = await RunRepo().CreateAsync(new PayrollRun
            {
                Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
                RunType = PayrollRunTypes.Regular, BranchId = branch,
                SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
                VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
            }, (await _db.AdminActorAsync()).UserId);
            var summary2 = await RunService().CalculateRunAsync(rerun, "test-providers", null,
                new[] { branch });
            Assert.Equal(1, summary2.CalculatedCount);
            var allocations2 = await ConfigRepo().ListSourceAllocationsAsync();
            Assert.Equal(allocations.Count + 1, allocations2.Count);
        }
        finally
        {
            await DeactivateSourceAsync(code);
            await DeactivateCommissionItemAsync("SALES_COMM_F");
            await DeactivateCommissionItemAsync("BASIC_F");
        }
    }

    [Fact]
    public async Task MatchingDirectRuleIsRecordedOnAllocations()
    {
        var branch = await _db.CreateBranchAsync("PDP-B8", "فرع قاعدة توزيع");
        var employeeId = await CreateEmployeeAsync("B8", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var customerId = await CreateCustomerAsync("B8");
        await SeedBookingAsync(branch, customerId, employeeId, 4000m, new DateOnly(2026, 1, 5));
        var code = await CreateSourceAsync("PDP-SRC-RULE", "bookings");
        await ConfigRepo().CreateDistributionRuleAsync(new PayrollDistributionRule
        {
            Id = Guid.NewGuid(), Code = code, NameAr = "قاعدة مصدر الاختبار",
            Method = PayrollDistributionMethods.Direct, Params = "{}", IsActive = true
        });
        try
        {
            var runId = await CreateRunAsync(branch);
            var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
                new[] { branch });
            Assert.Equal(1, summary.CalculatedCount);
            var allocations = await ConfigRepo().ListSourceAllocationsAsync();
            var mine = Assert.Single(allocations, a => a.EmployeeId == employeeId);
            Assert.Equal("direct", mine.AllocationMethod);
            Assert.Equal("v1", mine.RuleVersion);
        }
        finally
        {
            await DeactivateSourceAsync(code);
        }
    }

    [Fact]
    public async Task RunWithoutSourcesCalculatesAsBefore()
    {
        await ConfigRepo().SaveAttendanceSettingsAsync(
            PayrollAttendanceSettings.Defaults(), (await _db.AdminActorAsync()).UserId);
        var branch = await _db.CreateBranchAsync("PDP-B9", "فرع بلا مصادر");
        var employeeId = await CreateEmployeeAsync("B9", branch);
        await ApproveEmployeeAsync(employeeId, 30000m);
        var runId = await CreateRunAsync(branch);
        var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
            new[] { branch });
        Assert.Equal(1, summary.CalculatedCount);
        Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);
        var result = Assert.Single(await RunRepo().ListResultsAsync(runId));
        Assert.Equal(30000m, result.NetAmount);
    }

    [Fact]
    public async Task SimulationResolvesProviderValuesWithoutWritingSnapshots()
    {
        var branch = await _db.CreateBranchAsync("PDP-B10", "فرع محاكاة مزود");
        var employeeId = await CreateEmployeeAsync("B10", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        var customerId = await CreateCustomerAsync("B10");
        await SeedBookingAsync(branch, customerId, employeeId, 5000m, new DateOnly(2026, 1, 15));
        await SeedBasicSalaryItemAsync("BASIC_SALARY_SIM", "BASIC_SIM_F");
        await SeedCommissionItemAsync("SALES_COMMISSION_SIM", "SALES_COMM_SIM_F");
        var code = await CreateSourceAsync("PDP-SRC-SIM", "bookings");
        try
        {
            var before = await ConfigRepo().ListSourceAllocationsAsync();
            var result = await NetService().SimulateAsync(new PayrollSimulationRequest
            {
                EmployeeId = employeeId, Mode = "current", AsOfDate = new DateOnly(2026, 1, 15)
            });
            var commission = Assert.Single(result.Breakdown.Lines, l => l.Code == "SALES_COMMISSION_SIM");
            Assert.Equal(500m, commission.Amount);
            var after = await ConfigRepo().ListSourceAllocationsAsync();
            Assert.Equal(before.Count, after.Count);
        }
        finally
        {
            await DeactivateSourceAsync(code);
            await DeactivateCommissionItemAsync("SALES_COMM_SIM_F");
            await DeactivateCommissionItemAsync("BASIC_SIM_F");
        }
    }
}
