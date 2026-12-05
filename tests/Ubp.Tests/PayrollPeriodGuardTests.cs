using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حراس دورة المرتبات (0260 — تقرير مراجعة 2026-12-05):
/// (أ) دورة عادية واحدة لكل (فرع، مجموعة، فترة متداخلة) — على مستوى الاستعلام
///     وعلى مستوى الفهرس الفريد الجزئي؛
/// (ب) قفل نتائج الدورة + مجموع الدفعات لكل موظف داخل معاملة الصرف (سقف الصافي).
/// كل اختبار يستخدم فرعاً/فترة مستقلة حتى لا تتداخل البيانات بين اختبارات الصنف.
/// </summary>
public sealed class PayrollPeriodGuardTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollPeriodGuardTests(TestDb db) => _db = db;

    private PayrollRunRepository Runs => new(_db.Factory);

    private static DateOnly D(int month, int day = 1) => new(2026, month, day);

    private async Task<Guid> CreateRunAsync(Guid branch, Guid? group, DateOnly from, DateOnly to,
        string runType = PayrollRunTypes.Regular, string status = PayrollRunStatuses.Draft)
    {
        var actor = await _db.AdminActorAsync();
        var id = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs
                (id, status, run_type, branch_id, group_id, salary_from, salary_to,
                 variables_from, variables_to, created_by)
            VALUES (@id, @status, @runType, @branch, @group, @from, @to, @from, @to, @userId)
            """, new { id, status, runType, branch, group, from, to, userId = actor.UserId });
        return id;
    }

    private async Task<Guid> CreateGroupAsync(string code)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync(
            "INSERT INTO payroll_groups (id, code, name_ar) VALUES (@id, @code, @name)",
            new { id, code, name = "مجموعة " + code });
        return id;
    }

    [Fact]
    public async Task A_draft_run_blocks_a_second_regular_run_for_the_same_period()
    {
        var branch = await _db.CreateBranchAsync("PG1", "فرع حارس الفترة");
        var first = await CreateRunAsync(branch, null, D(1), D(1, 31));

        var overlap = await Runs.FindOverlappingRunIdAsync(branch, null, D(1), D(1, 31), null);

        Assert.Equal(first, overlap);
    }

    [Fact]
    public async Task A_cancelled_run_frees_the_period()
    {
        var branch = await _db.CreateBranchAsync("PG2", "فرع إلغاء الفترة");
        await CreateRunAsync(branch, null, D(2), D(2, 28), status: PayrollRunStatuses.Cancelled);

        var overlap = await Runs.FindOverlappingRunIdAsync(branch, null, D(2), D(2, 28), null);

        Assert.Null(overlap);
    }

    [Fact]
    public async Task Adjacent_periods_do_not_conflict_and_an_overlapping_one_does()
    {
        var branch = await _db.CreateBranchAsync("PG3", "فرع الفترات المتجاورة");
        await CreateRunAsync(branch, null, D(3), D(3, 31));

        // أبريل لا يتداخل مع مارس
        Assert.Null(await Runs.FindOverlappingRunIdAsync(branch, null, D(4), D(4, 30), null));
        // فترة متداخلة جزئياً مع مارس تُكتشف
        Assert.NotNull(await Runs.FindOverlappingRunIdAsync(branch, null, D(3, 15), D(4, 14), null));
        // دورة التسوية لا تحجب الفترة: تُنشأ على سبتمبر (بلا دورة عادية) والاستعلام يتجاهلها
        await CreateRunAsync(branch, null, D(9), D(9, 30), PayrollRunTypes.Adjustment);
        Assert.Null(await Runs.FindOverlappingRunIdAsync(branch, null, D(9), D(9, 30), null));
    }

    [Fact]
    public async Task Different_groups_do_not_conflict_but_a_branch_wide_run_does()
    {
        var branch = await _db.CreateBranchAsync("PG4", "فرع المجموعات");
        var groupA = await CreateGroupAsync("PGA");
        var groupB = await CreateGroupAsync("PGB");
        await CreateRunAsync(branch, groupA, D(5), D(5, 31));

        Assert.Null(await Runs.FindOverlappingRunIdAsync(branch, groupB, D(5), D(5, 31), null));
        Assert.NotNull(await Runs.FindOverlappingRunIdAsync(branch, groupA, D(5), D(5, 31), null));
        // دورة بلا مجموعة تغطي الفرع كله ⇒ تتعارض مع دورة أي مجموعة فيه
        Assert.NotNull(await Runs.FindOverlappingRunIdAsync(branch, null, D(5), D(5, 31), null));
    }

    [Fact]
    public async Task The_posting_guard_sees_only_posted_runs()
    {
        var branch = await _db.CreateBranchAsync("PG5", "فرع حارس الترحيل");
        var runId = await CreateRunAsync(branch, null, D(6), D(6, 30));

        Assert.Null(await Runs.FindOverlappingPostedRunIdAsync(branch, null, D(6), D(6, 30),
            Guid.CreateVersion7()));

        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE payroll_runs SET status = 'posted' WHERE id = @runId", new { runId });

        Assert.Equal(runId, await Runs.FindOverlappingPostedRunIdAsync(branch, null, D(6), D(6, 30),
            Guid.CreateVersion7()));
        // الدورة نفسها مستثناة (إعادة ترحيل/فتح لا تصطدم بنفسها)
        Assert.Null(await Runs.FindOverlappingPostedRunIdAsync(branch, null, D(6), D(6, 30), runId));
    }

    [Fact]
    public async Task The_unique_index_rejects_a_second_posted_run_for_the_same_period()
    {
        var branch = await _db.CreateBranchAsync("PG6", "فرع الفهرس الفريد");
        await CreateRunAsync(branch, null, D(7), D(7, 31), status: PayrollRunStatuses.Posted);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            CreateRunAsync(branch, null, D(7), D(7, 31), status: PayrollRunStatuses.Paid));

        Assert.Equal("23505", error.SqlState); // unique_violation
    }

    [Fact]
    public async Task Payment_balances_are_locked_and_sums_are_grouped_per_employee()
    {
        var branch = await _db.CreateBranchAsync("PG7", "فرع قفل الدفعات");
        var runId = await CreateRunAsync(branch, null, D(8), D(8, 31));
        var admin = await _db.AdminActorAsync();
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(first, new EmployeeInput
        {
            Code = "PG7-A", NameAr = "موظف قفل أول", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, admin.UserId);
        await _db.EmployeeRepo.CreateAsync(second, new EmployeeInput
        {
            Code = "PG7-B", NameAr = "موظف قفل ثانٍ", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, admin.UserId);

        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_results
                (id, payroll_run_id, employee_id, currency_code, gross_amount, deductions_amount,
                 net_amount, calculation_version)
            VALUES (@id1, @runId, @emp1, 'EGP', 10000, 2000, 8000, 'test'),
                   (@id2, @runId, @emp2, 'EGP', 5000, 1000, 4000, 'test')
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), runId,
            emp1 = first, emp2 = second
        });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_payments
                (id, payroll_run_id, employee_id, payment_method_code, amount, currency_code,
                 status, idempotency_key, paid_at)
            VALUES (@id1, @runId, @emp1, 'CASH', 3000, 'EGP', 'paid', @key1, now()),
                   (@id2, @runId, @emp1, 'CASH', 1000, 'EGP', 'paid', @key2, now())
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), runId, emp1 = first,
            key1 = "guard:" + runId + ":a1", key2 = "guard:" + runId + ":a2"
        });

        await using var tx = await connection.BeginTransactionAsync();
        var balances = await Runs.LockPaymentBalancesAsync(connection, tx, runId);
        var paid = await Runs.SumPaymentsForRunAsync(connection, tx, runId);
        await tx.RollbackAsync();

        Assert.Equal(8000m, balances[first]);
        Assert.Equal(4000m, balances[second]);
        Assert.Equal(4000m, paid[first]);       // دفعتان لنفس الموظف مجموعهما 4000
        Assert.False(paid.ContainsKey(second)); // لا دفعات للموظف الثاني
    }
}
