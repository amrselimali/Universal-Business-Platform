using Ubp.Application.Contracts;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تسريع الكود (2026-12-17): إيقاف التصيير المسبق المضاعف، ضغط الاستجابة،
/// ترويسات ملفات ثابتة مرقّمة، خفض تسجيل الطلبات الناجحة، عينة معالج ثانية
/// كاملة في فحص السيرفر، وتحقق جلسة باستعلام واحد. شرط صاحب المشروع:
/// لا كاش للبيانات، ومصدر البيانات الوحيد يبقى السيرفر — فكل تحقق جلسة
/// يقرأ من قاعدة البيانات مباشرة، والإلغاء يظهر فورًا في التحقق التالي.
/// </summary>
public sealed class SpeedupTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public SpeedupTests(TestDb db) => _db = db;

    private static readonly string RepoRoot = FindRepoRoot();

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    [Fact]
    public void Prerender_is_off_so_pages_render_once_on_the_server()
    {
        var app = Read("src", "Ubp.Web", "Components", "App.razor");
        Assert.Contains("new InteractiveServerRenderMode(prerender: false)", app);
        Assert.DoesNotContain("@rendermode=\"InteractiveServer\"", app);
    }

    [Fact]
    public void Response_compression_and_static_headers_without_data_cache()
    {
        var program = Read("src", "Ubp.Web", "Program.cs");
        Assert.Contains("AddResponseCompression()", program);
        Assert.Contains("UseResponseCompression()", program);
        // المرقّم بإصدار فقط يحتفظ به المتصفح طويلًا، وغيره يعيد التحقق.
        Assert.Contains("public,max-age=31536000,immutable", program);
        Assert.Contains("\"no-cache\"", program);
        // لا كاش بيانات جديد في مسار التحقق من الجلسة.
        var session = Read("src", "Ubp.Application", "Services", "AuthService.Session.cs");
        Assert.DoesNotContain("IMemoryCache", session);
        Assert.Contains("GetValidationAsync", session);
    }

    [Fact]
    public void Successful_fast_requests_are_not_logged_at_information()
    {
        var program = Read("src", "Ubp.Web", "Program.cs");
        Assert.Contains("LogEventLevel.Debug", program);
        Assert.Contains("elapsed > 1000", program);
    }

    [Fact]
    public void Server_cpu_sample_is_a_full_second()
    {
        var qa = Read("src", "Ubp.Application", "Services", "QaService.Audit.Server.cs");
        Assert.Contains("Task.Delay(1000, ct)", qa);
        Assert.DoesNotContain("Task.Delay(200, ct)", qa);
    }

    [Fact]
    public async Task Validate_session_reads_user_branch_and_revocation_from_database()
    {
        const string password = "Str0ng!Pass";
        var branchId = await _db.CreateBranchAsync(
            "S-" + Guid.NewGuid().ToString("N")[..6], "فرع تسريع");
        var username = "speed." + Guid.NewGuid().ToString("N")[..6];
        await _db.UserRepo.CreateAsync(new UserInput
        {
            Username = username,
            Name = username,
            IsActive = true,
            BranchIds = new List<Guid> { branchId },
            DefaultBranchId = branchId
        }, new PasswordHasher().Hash(password));

        var auth = _db.Auth();
        var login = await auth.LoginAsync(username, password, "127.0.0.1", "trace-speed");
        Assert.True(login.Success);
        Assert.NotNull(login.SessionId);

        var session = await auth.ValidateSessionAsync(
            login.SessionId!.Value, "127.0.0.1", "trace-speed");
        Assert.NotNull(session);
        Assert.Equal(username, session!.User.Username);
        Assert.Equal(branchId, session.BranchId);
        Assert.Contains(branchId, session.BranchIds);
        Assert.Contains(branchId, session.AllBranchIds);

        // بلا كاش: إلغاء الجلسة في قاعدة البيانات يظهر في التحقق التالي فورًا.
        await _db.SessionRepo.RevokeSessionAsync(login.SessionId.Value);
        var afterRevoke = await auth.ValidateSessionAsync(
            login.SessionId.Value, "127.0.0.1", "trace-speed");
        Assert.Null(afterRevoke);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
