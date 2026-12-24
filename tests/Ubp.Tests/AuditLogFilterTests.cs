using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// سجل الأنشطة الشامل: كل الفروع، جداول التشغيل بلغة التطبيق،
/// بحث برقم المستند، وأفعال بلغة التطبيق لا أكواد.
/// </summary>
public sealed class AuditLogFilterTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public AuditLogFilterTests(TestDb db) => _db = db;

    [Fact]
    public void Labels_are_app_language_not_codes()
    {
        Assert.Equal("سندات القبض والصرف", AuditLabels.Table("vouchers", "ar"));
        Assert.Equal("الحجوزات والخدمات المحجوزة", AuditLabels.Table("bookings", "ar"));
        Assert.Equal("الشفتات", AuditLabels.Table("cashier_shifts", "ar"));
        Assert.Equal("تعديل", AuditLabels.Action("UPDATE", "ar"));
        Assert.Equal("تصدير", AuditLabels.Action("EXPORT", "ar"));
        Assert.Equal("محاولة دخول فاشلة", AuditLabels.Action("LOGIN_FAILED", "ar"));
        Assert.Equal("تعديل — سندات القبض والصرف",
            AuditLabels.Movement("UPDATE", "vouchers", "ar"));
        Assert.Equal("رقم المستند", AuditLabels.Field("doc_no", "ar"));
        // جدول جديد غير معروف يظهر مقروءاً لا كوداً خاماً بسفلية.
        Assert.Equal("New table", AuditLabels.Table("new_table", "ar"));
        Assert.Contains("vouchers", AuditLabels.KnownTables);
        Assert.Contains("payroll_runs", AuditLabels.KnownTables);
        Assert.Contains("EXPORT", AuditLabels.KnownActions);
    }

    [Fact]
    public async Task All_branches_search_by_document_and_tables_union()
    {
        var actor = await _db.AdminActorAsync();
        var branch1 = await _db.CreateBranchAsync("AU1", "فرع سجل ١");
        var branch2 = await _db.CreateBranchAsync("AU2", "فرع سجل ٢");
        var audit = new AuditService(_db.AuditRepo);
        var a1 = Clone(actor, branch1);
        var a2 = Clone(actor, branch2);
        await audit.WriteAsync(a1, "vouchers", Guid.NewGuid().ToString(), "UPDATE",
            new { doc_no = "RCV-2026-000359", amount = 1000 },
            new { doc_no = "RCV-2026-000359", amount = 1200 });
        await audit.WriteAsync(a2, "bookings", "BK-2026-000423", "INSERT",
            null, new { doc_no = "BK-2026-000423" });
        await audit.WriteAsync(a2, "brand_new_table", "X1", "INSERT", null, null);

        var service = new AuditQueryService(_db.Permissions(), _db.AuditRepo, _db.UserRepo);

        // كل الفروع افتراضياً: حركتا الفرعين معاً.
        var all = await service.ListAsync(actor, new AuditFilter());
        Assert.Contains(all.Items, e => e.TableName == "vouchers" && e.BranchId == branch1);
        Assert.Contains(all.Items, e => e.TableName == "bookings" && e.BranchId == branch2);
        // اسم المستخدم الحقيقي يصل للشاشة.
        Assert.All(all.Items.Where(e => e.UserId == actor.UserId),
            e => Assert.False(string.IsNullOrWhiteSpace(e.Username)));

        // بحث برقم المستند داخل البيانات، وبرقم السجل نفسه.
        var byDoc = await service.ListAsync(actor,
            new AuditFilter { Search = "RCV-2026-000359" });
        Assert.Single(byDoc.Items);
        Assert.Equal("vouchers", byDoc.Items[0].TableName);
        var byRecord = await service.ListAsync(actor,
            new AuditFilter { Search = "BK-2026-000423" });
        Assert.Single(byRecord.Items);

        // فرع واحد يضيّق، وجدول تشغيل يفلتر.
        var oneBranch = await service.ListAsync(actor,
            new AuditFilter { BranchId = branch1 });
        Assert.DoesNotContain(oneBranch.Items, e => e.BranchId == branch2);
        var vouchers = await service.ListAsync(actor,
            new AuditFilter { TableName = "vouchers" });
        Assert.All(vouchers.Items, e => Assert.Equal("vouchers", e.TableName));

        // فلتر الجداول: المعروف كله + ما ظهر فعلاً في السجل.
        var tables = await service.GetFilterTablesAsync(actor);
        Assert.Contains("vouchers", tables);
        Assert.Contains("payroll_runs", tables);
        Assert.Contains("brand_new_table", tables);

        // فلتر اليوم بحدود بتوقيت مصر (+02) لا UTC: كان يرمي خطأ غير
        // متوقع لأن Npgsql لا يقبل إزاحة غير صفر لـtimestamptz.
        var cairoToday = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(2)).Date;
        var byDay = await service.ListAsync(actor, new AuditFilter
        {
            From = new DateTimeOffset(cairoToday, TimeSpan.FromHours(2)),
            To = new DateTimeOffset(cairoToday.AddDays(1), TimeSpan.FromHours(2))
        });
        Assert.Contains(byDay.Items, e => e.TableName == "vouchers");
        var yesterday = await service.ListAsync(actor, new AuditFilter
        {
            From = new DateTimeOffset(cairoToday.AddDays(-1), TimeSpan.FromHours(2)),
            To = new DateTimeOffset(cairoToday, TimeSpan.FromHours(2))
        });
        Assert.DoesNotContain(yesterday.Items, e => e.TableName == "vouchers");

        var users = await service.GetFilterUsersAsync(actor);
        Assert.Contains(users, u => u.Id == actor.UserId);
    }

    private static ActorContext Clone(ActorContext actor, Guid branchId) => new()
    {
        UserId = actor.UserId, Username = actor.Username, Name = actor.Name,
        IsAdmin = actor.IsAdmin, IsSuperAdmin = actor.IsSuperAdmin,
        Language = actor.Language, AllowedBranchIds = actor.AllowedBranchIds,
        CurrentBranchId = branchId, TraceId = actor.TraceId
    };
}
