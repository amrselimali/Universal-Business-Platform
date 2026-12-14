using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلتان 2 و3 من حزمة استكمال دورة المرتبات: أنواع إجازات مدفوعة/غير
/// مدفوعة (0284) تُخصم تلقائياً بلا مضاعفة، واعتماد التسوية اليدوية المسودة.
/// صلاحيات الشاشات تُتحقق بالبناء ومراجعة المسارات (لا اختبارات واجهة).
/// </summary>
public sealed class PayrollPhase23Tests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollPhase23Tests(TestDb db) => _db = db;

    private static PayrollLeaveRequest Leave(bool paid, string status = "approved",
        int fromDay = 5, int toDay = 7, decimal days = 3m) => new()
    {
        Id = Guid.NewGuid(), EmployeeId = Guid.NewGuid(), LeaveTypeCode = paid ? "annual" : "unpaid",
        FromDate = new DateOnly(2026, 1, fromDay), ToDate = new DateOnly(2026, 1, toDay),
        Days = days, Status = status, IsPaid = paid
    };

    [Fact]
    public void UnpaidApprovedLeaveDeductsByAbsenceBasis()
    {
        var hours = PayrollManualItems.ComputeUnpaidLeaveHours(
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31),
            new[] { Leave(paid: false) }, Array.Empty<PayrollAttendanceDaily>(), 8m);
        Assert.Equal(24m, hours);
    }

    [Fact]
    public void PaidOrDraftLeaveDoesNotDeduct()
    {
        var hours = PayrollManualItems.ComputeUnpaidLeaveHours(
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31),
            new[] { Leave(paid: true), Leave(paid: false, status: "draft") },
            Array.Empty<PayrollAttendanceDaily>(), 8m);
        Assert.Equal(0m, hours);
    }

    [Fact]
    public void UnpaidLeaveDoesNotDoubleCountAttendanceAbsenceOrOverlap()
    {
        var attendance = new[]
        {
            new PayrollAttendanceDaily { WorkDate = new DateOnly(2026, 1, 5), AbsenceHours = 8m }
        };
        var hours = PayrollManualItems.ComputeUnpaidLeaveHours(
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31),
            new[] { Leave(paid: false), Leave(paid: false, fromDay: 6, toDay: 8) },
            attendance, 8m);
        // 5 محسوب غياباً باليومية، و6 و7 مرة واحدة، و8 من الثانية = 3 أيام.
        Assert.Equal(24m, hours);
    }

    [Fact]
    public void MissingDayRuleExcludesUnpaidLeaveDates()
    {
        var rule = new PayrollManualItems.MissingAbsenceRule(true, false, false, false);
        var settings = new PayrollAttendanceSettings { HoursPerDay = 8m };
        var hours = PayrollManualItems.ComputeMissingAbsenceHours(
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 7), null, null,
            Array.Empty<PayrollAttendanceDaily>(), new HashSet<DateOnly>(), settings,
            timeManaged: true, rule,
            new HashSet<DateOnly> { new(2026, 1, 5), new(2026, 1, 6), new(2026, 1, 7) });
        Assert.Equal(0m, hours);
    }

    [Fact]
    public async Task LeaveTypePaidFlagFlowsToRequestsAndAdjustmentApproval()
    {
        var ops = new PayrollOperationsRepository(_db.Factory);
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("P23", "فرع اختبار");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "P23-1", NameAr = "موظف مرحلة ثانية", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);

        await ops.UpsertLeaveTypeAsync(new PayrollLeaveType
            { Code = "unpaid23", Name = "بدون أجر", IsPaid = false });
        var leaveId = await ops.CreateLeaveAsync(new PayrollLeaveRequest
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, LeaveTypeCode = "unpaid23",
            FromDate = new DateOnly(2026, 2, 2), ToDate = new DateOnly(2026, 2, 3),
            Days = 2m, Status = "approved"
        });
        var paidLeaveId = await ops.CreateLeaveAsync(new PayrollLeaveRequest
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, LeaveTypeCode = "annual-unknown",
            FromDate = new DateOnly(2026, 2, 4), ToDate = new DateOnly(2026, 2, 4),
            Days = 1m, Status = "approved"
        });
        var rows = await ops.ListLeavesAsync(new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28), employeeId);
        Assert.False(rows.Single(r => r.Id == leaveId).IsPaid);
        Assert.True(rows.Single(r => r.Id == paidLeaveId).IsPaid);

        var adjustmentId = await ops.CreateAdjustmentAsync(new PayrollAdjustment
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, Amount = 100m,
            EffectiveDate = new DateOnly(2026, 2, 10), Status = "draft"
        });
        Assert.True(await ops.ApproveAdjustmentAsync(adjustmentId));
        Assert.False(await ops.ApproveAdjustmentAsync(adjustmentId));
        var adjustments = await ops.ListAdjustmentsAsync(
            new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28), employeeId);
        Assert.Equal("approved", adjustments.Single(a => a.Id == adjustmentId).Status);
    }
}
