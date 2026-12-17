using Dapper;
using Microsoft.Extensions.Caching.Memory;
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
/// فيكستشر الصافي السالب (0313): قاعدة نظيفة ببناء من مرحلتين (نمط
/// PayrollDataProviderFixture) لأن الميجريشنات تحتاج حساب payroll_payable الافتراضي
/// في منتصفها، ثم بذر المدير.
/// </summary>
public sealed class PayrollNegativeNetFixture
{
    public DatabaseOptions Options { get; }
    public NpgsqlConnectionFactory Factory { get; }
    public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());

    public PayrollNegativeNetFixture()
    {
        Options = new DatabaseOptions
        {
            ConnectionString = TestDb.AdminConnection,
            MigrationConnectionString = TestDb.AdminConnection,
            QaConnectionString = TestDb.AdminConnection,
            AutoMigrate = false
        };
        using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            connection.Open();
            connection.Execute("DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
        }
        Factory = new NpgsqlConnectionFactory(Options);
        new MigrationRunner(Options).Run();
        SeedPostingDefaults().GetAwaiter().GetResult();
        var phase2 = new MigrationRunner(Options).Run();
        if (!phase2.Success)
            throw new InvalidOperationException("Negative-net fixture migrations failed: " + phase2.Error);
        Seed().GetAwaiter().GetResult();
    }

    /// <summary>حسابا الترحيل اللازمان: المستحقات (قيد الاستحقاق) وسلف الموظفين (0313).</summary>
    private async Task SeedPostingDefaults()
    {
        await using var connection = await Factory.OpenAsync();
        var payable = Guid.CreateVersion7();
        var advances = Guid.CreateVersion7();
        await connection.ExecuteAsync(
            "INSERT INTO accounts (id, code, name_ar, path, account_type) VALUES " +
            "(@payable, '9999', 'مستحقات مرتبات اختبار', '/9999/', 'liability_payable');" +
            "INSERT INTO accounts (id, code, name_ar, path, account_type) VALUES " +
            "(@advances, '9998', 'سلف موظفين اختبار', '/9998/', 'asset_current');" +
            "INSERT INTO posting_defaults (setting_key, account_id) VALUES ('payroll_payable', @payable) " +
            "ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id;" +
            "INSERT INTO posting_defaults (setting_key, account_id) VALUES ('employee_advances', @advances) " +
            "ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id;",
            new { payable, advances });
    }

    private async Task Seed()
    {
        var seeder = new DataSeeder(new SettingsRepository(Factory), new UserRepository(Factory),
            new PasswordHasher(), new BootstrapOptions { SuperAdminPassword = TestDb.AdminPassword },
            NullLogger<DataSeeder>.Instance);
        await seeder.SeedAsync();
    }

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
        var branch = await new BranchRepository(Factory)
            .CreateAsync(new BranchInput { Code = code, NameAr = nameAr });
        return branch.Id;
    }

    public EmployeeRepository EmployeeRepo => new(Factory);
}
