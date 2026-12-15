using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>أساس مجدول اليوم في تفصيل الغياب: الوردية السارية أو مواعيد الموظف.</summary>
public sealed class PayrollAmountDetailScheduledBasisTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollAmountDetailScheduledBasisTests(TestDb db) => _db = db;

    private PayrollAmountDetailService Service() => new(
        _db.Factory, new PayrollConfigurationRepository(_db.Factory));

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<Guid> SqlGuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    [Fact]
    public async Task Absence_detail_shows_scheduled_basis_of_the_day()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("AD-SB", "فرع أساس المجدول");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "AD-SB-1", NameAr = "موظفة المجدول", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var basicItem = await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, category_code)
            VALUES (@id, 'AD_SB_BASIC', 'راتب أساسي', 'earning') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        await SqlAsync("""
            INSERT INTO payroll_employee_items (id, employee_id, payroll_item_id,
                is_active, amount)
            VALUES (@id, @employee, @item, true, 6200)
            """, new { id = Guid.CreateVersion7(), employee = employeeId, item = basicItem });
        var shiftId = await SqlGuidAsync("""
            INSERT INTO attendance_shifts (id, branch_id, code, name_ar, start_time,
                end_time, grace_minutes, late_basis)
            VALUES (@id, @branch, 'AD-SB-SH', 'م نصر - ريسيبشن صباحى', '10:00',
                '18:00', 15, 'appointments') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        await SqlAsync("""
            INSERT INTO attendance_shift_assignments (id, employee_id, shift_id,
                effective_from)
            VALUES (@id, @employee, @shift, '2026-11-01')
            """, new { id = Guid.CreateVersion7(), employee = employeeId, shift = shiftId });
        // موعدان مجموعهما 20 ساعة في يوم واحد — سبب مجدول 20 بدل 8.
        await SqlAsync("""
            INSERT INTO appointments (branch_id, employee_id, starts_at, ends_at)
            VALUES (@branch, @employee, '2026-11-26T08:00:00Z', '2026-11-26T18:00:00Z'),
                   (@branch, @employee, '2026-11-26T18:00:00Z', '2026-11-27T04:00:00Z')
            """, new { branch, employee = employeeId });
        var runId = await SqlGuidAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to)
            VALUES (@id, 'calculated', @branch, '2026-12-01', '2026-12-31',
                '2026-11-24', '2026-12-23') RETURNING id
            """, new { id = Guid.CreateVersion7(), branch });
        await SqlAsync("""
            INSERT INTO attendance_daily (id, employee_id, work_date, worked_hours,
                overtime_hours, absence_hours, check_in, check_out, status)
            VALUES (@id, @employee, '2026-11-26', 8.07, 0, 11.93, '10:06', '18:10',
                'approved')
            """, new { id = Guid.CreateVersion7(), employee = employeeId });

        var lines = await Service().ListSourceLinesAsync(
            runId, employeeId, "ABSENCE_DEDUCTION", 298.25m);

        var day = Assert.Single(lines, l => l.Date == new DateOnly(2026, 11, 26));
        Assert.Contains("أساس المجدول", day.InfoAr);
        Assert.Contains("م نصر - ريسيبشن صباحى", day.InfoAr);
        Assert.Contains("10:00", day.InfoAr);
        Assert.Contains("مواعيد الموظف", day.InfoAr);
        Assert.Contains("1200 دقيقة", day.InfoAr);
        Assert.Contains("المجدول المطبق 20", day.InfoAr);
        Assert.Contains("سماح 15", day.InfoAr);
        Assert.Contains("Scheduled basis", day.InfoEn);
    }

}
