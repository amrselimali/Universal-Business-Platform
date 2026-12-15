using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// قفل حساب المرتبات قبل بدء الحساب: دورتان متزامنتان لا تحسبان نفس
/// التسوية المعتمدة مرتين — الثانية تُرفض حتى ينتهي حساب الأولى.
/// </summary>
public sealed class PayrollCalculationLockDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollCalculationLockDbTests(TestDb db) => _db = db;

    [Fact]
    public async Task SecondCalculationLockIsRefusedUntilFirstIsReleased()
    {
        var repo = new PayrollOperationsRepository(_db.Factory);
        var first = await repo.TryAcquirePayrollCalculationLockAsync();
        Assert.NotNull(first);
        try
        {
            var second = await repo.TryAcquirePayrollCalculationLockAsync();
            Assert.Null(second);
        }
        finally
        {
            await first!.DisposeAsync();
        }
        var third = await repo.TryAcquirePayrollCalculationLockAsync();
        Assert.NotNull(third);
        await third!.DisposeAsync();
    }

    [Fact]
    public async Task RunEmployeeStatesCarryEmployeeNameCodeAndBranch()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("LOCK-B1", "فرع جدول الحالة");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "LOCK-E1", NameAr = "موظف جدول الحالة", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var runs = new PayrollRunRepository(_db.Factory);
        var runId = await runs.CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 1, 1), SalaryTo = new DateOnly(2026, 1, 31),
            VariablesFrom = new DateOnly(2026, 1, 1), VariablesTo = new DateOnly(2026, 1, 31)
        }, actor.UserId);
        await runs.UpsertRunEmployeeAsync(runId, employeeId, 1,
            PayrollRunEmployeeStatuses.Skipped, branch, null, "test",
            "PAYROLL_EMPLOYEE_NOT_APPROVED");
        var state = Assert.Single(await runs.ListRunEmployeesAsync(runId));
        Assert.Equal("موظف جدول الحالة", state.EmployeeNameAr);
        Assert.Equal("LOCK-E1", state.EmployeeCode);
        Assert.Equal("فرع جدول الحالة", state.BranchNameAr);
    }
}
