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

/// <summary>جزء من Cleanup0256Tests (تقسيم لسقف 300 سطر).</summary>
public sealed partial class Cleanup0256Tests
{
    [Fact]
    public async Task Cancel_consumed_advance_is_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("V26-B5", "فرع الرفض");
        var treasury = await _db.CreateTreasuryAsync(actor.UserId, branch, "V26-T5", chart["1101"].Id);
        var employeeId = await _db.CreateEmployeeAsync("V26-E5", "موظف الرفض", branch);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 300,
            DocDate = new DateTime(2026, 5, 1)
        }, actor.UserId);
        var plan = await repo.CreatePlanAsync(new EmployeeAdvancePlanInput
        {
            AdvanceId = advance.Id, Count = 3, FirstDueDate = new DateTime(2026, 6, 1)
        }, actor.UserId);

        var postedRunId = Guid.CreateVersion7();
        await using (var c = await _db.Factory.OpenAsync())
        {
            await c.ExecuteAsync(
                "INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from, variables_to) " +
                "VALUES (@id, 'posted', '2026-06-01', '2026-06-30', '2026-06-01', '2026-06-30')",
                new { id = postedRunId });
            await c.ExecuteAsync(
                "INSERT INTO employee_advance_settlements (id, doc_no, branch_id, employee_id, advance_id, " +
                "installment_id, settle_date, amount, method, offset_account_id, credit_account_id, " +
                "payroll_run_id, origin) VALUES (@id, 'V26-ADS-2', @branch, @emp, @adv, @inst, " +
                "'2026-06-01', 100, 'payroll', @acc, @acc, @run, 'engine')",
                new
                {
                    id = Guid.CreateVersion7(), branch, emp = employeeId, adv = advance.Id,
                    inst = plan[0].Id, acc = chart["2210"].Id, run = postedRunId
                });
            await c.ExecuteAsync(
                "UPDATE employee_advance_installments SET paid_amount = 100, status = 'paid' WHERE id = @id",
                new { id = plan[0].Id });
        }

        var shiftId = await _db.OpenShiftAsync(branch, treasury, actor.UserId);
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEditRepo.DeleteLineAsync(new ShiftLineDeleteInput
            {
                ShiftId = shiftId, EntityType = "employee_advance", DocId = advance.Id
            }, actor.UserId));
        Assert.Equal("validation.advance_consumed_in_posted_run", ex.Code);

        await using var c2 = await _db.Factory.OpenAsync();
        Assert.Equal("posted", await c2.ExecuteScalarAsync<string>(
            "SELECT status FROM employee_advances WHERE id = @id", new { id = advance.Id }));
        Assert.Equal(0, await c2.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM journal_entries WHERE reversal_of_id = @id",
            new { id = advance.JournalEntryId!.Value }));
    }

    private static async Task<bool> HasColumnAsync(NpgsqlConnection c, string table, string column) =>
        await c.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM information_schema.columns " +
            "WHERE table_schema = 'public' AND table_name = @t AND column_name = @c)",
            new { t = table, c = column });
}
