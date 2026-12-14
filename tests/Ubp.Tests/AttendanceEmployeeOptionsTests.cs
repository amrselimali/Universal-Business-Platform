using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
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

    [Fact]
    public async Task Appointment_employee_source_shows_time_managed_only()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("ATT-B-TM", "فرع دوام");
        var managedId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(managedId, new EmployeeInput
        {
            Code = "ATT-E-TM", NameAr = "موظف إدارة وقت", BranchId = branch
        }, actor.UserId);
        await new PayrollFoundationRepository(_db.Factory).SaveProfileAsync(managedId,
            new PayrollEmployeeProfileInput { TimeManagementEnabled = true });
        var plainId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(plainId, new EmployeeInput
        {
            Code = "ATT-E-PLAIN", NameAr = "موظف بلا إدارة وقت", BranchId = branch
        }, actor.UserId);

        // مصدر قائمة شاشة الدوام: الخاضعون لإدارة الوقت فقط.
        var managed = await _db.EmployeeRepo.ListActiveOptionsAsync(
            new[] { branch }, false, timeManagedOnly: true);
        Assert.Contains(managed, e => e.Id == managedId);
        Assert.DoesNotContain(managed, e => e.Id == plainId);
    }
}
