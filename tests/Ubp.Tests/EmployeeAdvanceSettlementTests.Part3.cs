using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من EmployeeAdvanceSettlementTests — إلغاء تسوية المرتب قبل ترحيل الدورة.</summary>
public sealed partial class EmployeeAdvanceSettlementTests
{
    /// <summary>
    /// حالة صاحب المشروع: سلفة 185 صُرفت، حساب الدورة خصمها كاملة فصار المتبقي
    /// صفرًا، ثم «إلغاء تسوية المرتب» يعيد القسط مفتوحًا والمتبقي 185، فتُسوّى
    /// على حساب (مدين الحساب / دائن سلف العاملين) وإعادة حساب الدورة لا تعيد
    /// خصمها. وبعد ترحيل الدورة يُرفض الإلغاء.
    /// </summary>
    [Fact]
    public async Task Cancel_payroll_settlement_reopens_185_for_account_settlement()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S10", "فرع إلغاء تسوية المرتب");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T10", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E10",
            "موظفة السلفة 185", chart["5300"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);
        var operations = new PayrollOperationsRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 185,
            DocDate = new DateTime(2026, 12, 5)
        }, actor.UserId);
        var plan = await repo.CreatePlanAsync(new EmployeeAdvancePlanInput
        {
            AdvanceId = advance.Id, Count = 1, FirstDueDate = new DateTime(2026, 12, 5)
        }, actor.UserId);

        var runId = Guid.CreateVersion7();
        var itemId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO payroll_runs
                    (id, status, salary_from, salary_to, variables_from, variables_to)
                VALUES (@id, 'calculated', '2026-12-01', '2026-12-31',
                        '2026-11-24', '2026-12-23')
                """, new { id = runId });
            await c.ExecuteAsync("""
                INSERT INTO payroll_items (id, code, name_ar, category_code, nature, account_id)
                VALUES (@id, 'ADS-DED-10', 'خصم سلف الموظفين', 'deduction', 'deduction', @account)
                """, new { id = itemId, account = chart["2210"].Id });
        }

        // حساب الدورة: القسط مستحق 185 فيستهلكه المحرك كاملًا.
        var due = await operations.ListDueAdvanceInstallmentsAsync(employeeId,
            new DateOnly(2026, 11, 24), new DateOnly(2026, 12, 23), runId);
        Assert.Equal(185m, Assert.Single(due).DueAmount);
        await repo.ConsumePayrollDeductionsAsync(new PayrollEngineConsumptionInput(
            runId, employeeId, new DateOnly(2026, 12, 23), itemId, chart["2210"].Id,
            null, null, due, Array.Empty<DuePenaltyRow>(), 185m, 0m), actor.UserId);

        var settledRow = Assert.Single(await repo.ListDetailedAsync(
            new EmployeeAdvanceFilter { BranchId = branch }));
        Assert.Equal(185m, settledRow.PaidAmount);
        Assert.Equal(0m, settledRow.RemainingAmount);
        Assert.Equal("paid", Assert.Single(await repo.ListInstallmentsAsync(advance.Id)).Status);
        var movement = Assert.Single(await repo.ListMovementsAsync(advance.Id));
        Assert.Equal(EmployeeAdvanceSettlementMethods.Payroll, movement.Method);
        Assert.Equal(runId, movement.PayrollRunId);
        Assert.Equal("calculated", movement.PayrollRunStatus);

        // إلغاء تسوية المرتب: القسط يعود مفتوحًا والمتبقي 185، وقيد الصرف كما هو.
        await repo.CancelPayrollSettlementAsync(movement.Id, actor.UserId);
        var reopened = Assert.Single(await repo.ListDetailedAsync(
            new EmployeeAdvanceFilter { BranchId = branch }));
        Assert.Equal(0m, reopened.PaidAmount);
        Assert.Equal(185m, reopened.RemainingAmount);
        Assert.Equal(EmployeeAdvanceSettleStatuses.Open, reopened.SettleStatus);
        var installment = Assert.Single(await repo.ListInstallmentsAsync(advance.Id));
        Assert.Equal(plan[0].Id, installment.Id);
        Assert.Equal(0m, installment.PaidAmount);
        Assert.Equal("open", installment.Status);
        Assert.Empty(await repo.ListMovementsAsync(advance.Id));

        // التسوية على حساب: مدين الحساب المختار / دائن حساب سلف العاملين.
        var accountSettlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            AdvanceId = advance.Id, InstallmentId = installment.Id, Amount = 185,
            Method = EmployeeAdvanceSettlementMethods.Account,
            OffsetAccountId = chart["5100"].Id, SettleDate = new DateTime(2026, 12, 26)
        }, actor.UserId);
        Assert.Equal(0m, accountSettlement.RemainingAmount);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var lines = (await c.QueryAsync<(Guid AccountId, decimal Debit, decimal Credit)>(
                "SELECT account_id AS AccountId, debit AS Debit, credit AS Credit " +
                "FROM journal_entry_lines WHERE entry_id = @id ORDER BY line_no",
                new { id = accountSettlement.JournalEntryId })).ToList();
            Assert.Equal(2, lines.Count);
            Assert.Equal(chart["5100"].Id, lines[0].AccountId);
            Assert.Equal(185m, lines[0].Debit);
            Assert.Equal(chart["5300"].Id, lines[1].AccountId);
            Assert.Equal(185m, lines[1].Credit);
        }

        // إعادة حساب الدورة: لا مستحق ولا استهلاك سابق يدمج، فلا خصم من جديد.
        var dueAfter = await operations.ListDueAdvanceInstallmentsAsync(employeeId,
            new DateOnly(2026, 11, 24), new DateOnly(2026, 12, 23), runId);
        Assert.Empty(dueAfter);

        // بعد ترحيل الدورة يُرفض الإلغاء.
        var postedAdvance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 50,
            DocDate = new DateTime(2026, 12, 6)
        }, actor.UserId);
        var postedPlan = await repo.CreatePlanAsync(new EmployeeAdvancePlanInput
        {
            AdvanceId = postedAdvance.Id, Count = 1, FirstDueDate = new DateTime(2026, 12, 6)
        }, actor.UserId);
        var postedRunId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO payroll_runs
                    (id, status, salary_from, salary_to, variables_from, variables_to)
                VALUES (@id, 'posted', '2026-12-01', '2026-12-31',
                        '2026-11-24', '2026-12-23')
                """, new { id = postedRunId });
        }
        var postedSettlementId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO employee_advance_settlements
                    (id, doc_no, branch_id, employee_id, advance_id, installment_id,
                     settle_date, amount, method, offset_account_id, credit_account_id,
                     payroll_run_id, payroll_item_id, created_by, origin)
                VALUES (@id, 'ADS-POSTED-1', @branch, @employee, @advance, @installment,
                        '2026-12-23', 50, 'payroll', @offset, @credit, @run, @item,
                        @user, 'engine')
                """, new
            {
                id = postedSettlementId, branch, employee = employeeId,
                advance = postedAdvance.Id, installment = postedPlan[0].Id,
                offset = chart["2210"].Id, credit = chart["5300"].Id,
                run = postedRunId, item = itemId, user = actor.UserId
            });
        }
        await Assert.ThrowsAsync<Ubp.Core.Results.ValidationAppException>(
            () => repo.CancelPayrollSettlementAsync(postedSettlementId, actor.UserId));
    }

    /// <summary>
    /// حالة صاحب المشروع: سطر تسجيل مربوط بلا سلفة (تسوية عدّاد 68.27 على
    /// حساب جزاءات العاملين) سُوّي «ضمن المرتب» فصار المتبقي صفرًا بانتظار
    /// ترحيل المرتب؛ السطر يعرض تسويته القابلة للإلغاء، وإلغاؤها يعيد
    /// المبلغ متبقيًا على السطر نفسه.
    /// </summary>
    [Fact]
    public async Task Linked_posting_payroll_settlement_can_be_cancelled_from_the_line()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.EmployeePenaltyRevenue, chart["4100"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.EmployeePenalties, chart["5200"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.PayrollDeductionsPayable, chart["2210"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S11", "فرع تسوية العداد");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E11",
            "هبة فرجينيا", chart["5410"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var penalty = await repo.CreatePenaltyAsync(new EmployeePenaltyInput
        {
            BranchId = branch, EmployeeId = employeeId, Amount = 68.27m,
            DocDate = new DateTime(2026, 12, 23), Notes = "تسوية عداد 2"
        }, actor.UserId);
        var filter = new EmployeeAdvanceFilter { BranchId = branch, EmployeeId = employeeId };
        var posting = Assert.Single(await repo.ListLinkedPostingsAsync(filter));
        Assert.Equal(68.27m, posting.Debit - posting.Credit);
        Assert.Null(posting.PendingPayrollSettlementId);

        var runId = Guid.CreateVersion7();
        var itemId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO payroll_runs
                    (id, status, salary_from, salary_to, variables_from, variables_to)
                VALUES (@id, 'calculated', '2026-12-01', '2026-12-31',
                        '2026-11-24', '2026-12-23')
                """, new { id = runId });
            await c.ExecuteAsync("""
                INSERT INTO payroll_items (id, code, name_ar, category_code, nature, account_id)
                VALUES (@id, 'ADS-DED-11', 'جزاءات العاملين', 'deduction', 'deduction', @account)
                """, new { id = itemId, account = chart["2210"].Id });
        }

        var settlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            SourceLineId = posting.LineId, EmployeeId = employeeId, Amount = 68.27m,
            Method = EmployeeAdvanceSettlementMethods.Payroll,
            PayrollRunId = runId, PayrollItemId = itemId,
            SettleDate = new DateTime(2026, 12, 23)
        }, actor.UserId);
        Assert.Null(settlement.JournalEntryId);

        var pending = Assert.Single(await repo.ListLinkedPostingsAsync(filter));
        Assert.True(pending.PendingPayroll);
        Assert.Equal(68.27m, pending.SettledAmount);
        Assert.Equal(settlement.Id, pending.PendingPayrollSettlementId);

        await repo.CancelPayrollSettlementAsync(pending.PendingPayrollSettlementId!.Value,
            actor.UserId);
        var reopened = Assert.Single(await repo.ListLinkedPostingsAsync(filter));
        Assert.False(reopened.PendingPayroll);
        Assert.Equal(0m, reopened.SettledAmount);
        Assert.Equal(68.27m, reopened.Debit - reopened.Credit - reopened.SettledAmount);
        Assert.Null(reopened.PendingPayrollSettlementId);
    }
}
