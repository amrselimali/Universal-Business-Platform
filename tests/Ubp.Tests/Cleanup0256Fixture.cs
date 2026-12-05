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

public sealed class Cleanup0256Fixture
{
    public string? Phase1Error { get; private set; }
    public bool Phase1Succeeded => Phase1Error is null;
    public bool Phase2Success { get; private set; }
    public string? Phase2Error { get; private set; }
    public List<string> AppliedScripts { get; private set; } = new();

    public DatabaseOptions Options { get; }
    public NpgsqlConnectionFactory Factory { get; }
    public IMemoryCache Cache { get; }

    public Cleanup0256Fixture()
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
        Cache = new MemoryCache(new MemoryCacheOptions());
        var phase1 = new MigrationRunner(Options).Run();
        Phase1Error = phase1.Success ? null : phase1.Error;
        SeedPayrollPayableDefault().GetAwaiter().GetResult();
        var phase2 = new MigrationRunner(Options).Run();
        Phase2Success = phase2.Success;
        Phase2Error = phase2.Error;
        AppliedScripts = new MigrationRunner(Options).GetAppliedScripts()
            .Select(x => x.Name).ToList();
        if (!Phase2Success)
            throw new InvalidOperationException("Cleanup0256 migrations failed: " + Phase2Error);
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

    public PermissionService Permissions() =>
        new(new PermissionRepository(Factory), Cache);

    public AuditService Audit() => new(new AuditRepository(Factory));

    public EmployeeAdvanceService AdvanceService() =>
        new(new EmployeeAdvanceRepository(Factory), Permissions(), Audit(),
            new AccountingSettingsRepository(Factory), new PayrollConfigurationRepository(Factory));

    public AccountingSettingsService AccountingSettings() => new(
        new AccountingSettingsRepository(Factory), new AccountRepository(Factory),
        new JournalRepository(Factory), AccountService(), Permissions(), Audit(),
        new PayrollConfigurationRepository(Factory));

    public AccountService AccountService() =>
        new(new AccountRepository(Factory), Permissions(), Audit());

    public ShiftEditRepository ShiftEditRepo => new(Factory);

    public async Task<ActorContext> AdminActorAsync()
    {
        var admin = await new UserRepository(Factory).GetAuthByUsernameAsync("admin")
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
        var branch = await new BranchRepository(Factory).CreateAsync(
            new BranchInput { Code = code, NameAr = nameAr });
        return branch.Id;
    }

    public async Task<Guid> CreateTreasuryAsync(Guid userId, Guid branchId, string code, Guid accountId)
    {
        var treasuryId = Guid.CreateVersion7();
        await new TreasuryRepository(Factory).CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branchId, Code = code, NameAr = "خزينة " + code,
            TreasuryType = TreasuryTypes.Cash, AccountId = accountId
        }, userId);
        return treasuryId;
    }

    public async Task<Guid> CreateEmployeeAsync(string code, string nameAr, Guid branchId)
    {
        var employeeId = Guid.CreateVersion7();
        var admin = await AdminActorAsync();
        await new EmployeeRepository(Factory).CreateAsync(employeeId, new EmployeeInput
        {
            Code = code, NameAr = nameAr, BranchId = branchId
        }, admin.UserId);
        return employeeId;
    }

    public async Task<Dictionary<string, Account>> SeedAccountingAsync()
    {
        var actor = await AdminActorAsync();
        await AccountingSettings().LoadDefaultTreeAsync(actor);
        var accounts = await new AccountRepository(Factory).ListAllAsync(true);
        return accounts.ToDictionary(a => a.Code, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<JournalEntry> PostBalancedEntryAsync(Guid branchId, DateTime date,
        Guid debitAccount, Guid creditAccount, decimal amount)
    {
        var actor = await AdminActorAsync();
        var service = new JournalEntryService(new JournalEntryRepository(Factory),
            new JournalPostingRepository(Factory), new AccountRepository(Factory),
            new JournalRepository(Factory), Permissions(), Audit());
        var journal = await new JournalRepository(Factory).GetByCodeAsync("GEN")
                      ?? throw new InvalidOperationException("Journal missing: GEN");
        var detail = await service.CreateAsync(actor, new JournalEntryInput
        {
            JournalId = journal.Id, BranchId = branchId, EntryDate = date,
            Description = "قيد اختبار",
            Lines =
            {
                new JournalEntryLineInput { AccountId = debitAccount, Debit = amount },
                new JournalEntryLineInput { AccountId = creditAccount, Credit = amount }
            }
        });
        return await service.PostAsync(actor, detail.Header.Id);
    }

    public async Task<Guid> OpenShiftAsync(Guid branchId, Guid treasuryId, Guid userId)
    {
        var shiftId = Guid.CreateVersion7();
        await using var connection = await Factory.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO cashier_shifts (id, branch_id, treasury_id, user_id, code, opened_at, status) " +
            "VALUES (@id, @branch, @treasury, @user, @code, now(), 'open')",
            new { id = shiftId, branch = branchId, treasury = treasuryId, user = userId, code = "V26-SH-" + shiftId.ToString("N")[..8] });
        return shiftId;
    }
}
