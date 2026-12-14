using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// قائمة موظفي شاشة الحضور: كل الموظفين النشطين بالفرع، لا منفذو الخدمات فقط
/// (ListOptionsAsync تشترط is_service_executor فتُخفي باقي الموظفين عن التسجيل اليدوي).
/// </summary>
public sealed class AttendanceEmployeeOptionsTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public AttendanceEmployeeOptionsTests(TestDb db) => _db = db;

    [Fact]
    public async Task Active_non_executor_employee_appears_in_attendance_employee_source()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("ATT-B-1", "فرع حضور");
        var regularId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(regularId, new EmployeeInput
        {
            Code = "ATT-E-1", NameAr = "موظف حضور عادي", BranchId = branch,
            IsServiceExecutor = false
        }, actor.UserId);
        var executorId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(executorId, new EmployeeInput
        {
            Code = "ATT-E-2", NameAr = "منفذ خدمة حضور", BranchId = branch,
            IsServiceExecutor = true
        }, actor.UserId);

        // مصدر قائمة شاشة الحضور بعد الإصلاح: كل النشطين، والفلترة بالفرع في الشاشة.
        var all = await _db.EmployeeRepo.ListActiveOptionsAsync(Array.Empty<Guid>(), true);
        Assert.Contains(all, e => e.Id == regularId);
        Assert.Contains(all, e => e.Id == executorId);

        // قائمة منفذي الخدمات القديمة كانت تُخفي الموظف العادي — سبب المشكلة.
        var executorsOnly = await _db.EmployeeRepo.ListOptionsAsync();
        Assert.DoesNotContain(executorsOnly, e => e.Id == regularId);
        Assert.Contains(executorsOnly, e => e.Id == executorId);
    }
}
