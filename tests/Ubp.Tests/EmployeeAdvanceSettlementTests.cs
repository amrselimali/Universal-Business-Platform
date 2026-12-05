using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// شاشة سلف وقروض الموظفين: التسويات (نقدًا/حساب/مرتب)، خطة التقسيط، والتقاط التسجيلات
/// الجديدة على حساب تحميل الجلسة العلاجية لكل موظف وحساب سلف الموظفين العام — 0226.
/// </summary>
public sealed partial class EmployeeAdvanceSettlementTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public EmployeeAdvanceSettlementTests(TestDb db) => _db = db;

    [Fact]
    public async Task Cash_settlement_posts_entry_and_reduces_remaining()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S1", "فرع تسوية السلفة");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T1", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E1", "موظف السلفة",
            chart["5300"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 200,
            DocDate = new DateTime(2026, 4, 10)
        }, actor.UserId);

        var settlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            AdvanceId = advance.Id, Amount = 80,
            Method = EmployeeAdvanceSettlementMethods.Cash, TreasuryId = treasury,
            SettleDate = new DateTime(2026, 4, 20)
        }, actor.UserId);

        Assert.Equal(120m, settlement.RemainingAmount);
        Assert.StartsWith("ADS", settlement.DocNo);
        Assert.NotNull(settlement.JournalEntryId);

        var filter = new EmployeeAdvanceFilter { BranchId = branch, Status = EmployeeAdvanceSettleStatuses.All };
        var row = Assert.Single(await repo.ListDetailedAsync(filter));
        Assert.Equal(80m, row.PaidAmount);
        Assert.Equal(120m, row.RemainingAmount);
        Assert.Equal(EmployeeAdvanceSettleStatuses.Partial, row.SettleStatus);
        Assert.Empty(await repo.ListDetailedAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch, Status = EmployeeAdvanceSettleStatuses.Open
        }));
        Assert.Single(await repo.ListDetailedAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch, Status = EmployeeAdvanceSettleStatuses.Partial
        }));

        var movement = Assert.Single(await repo.ListMovementsAsync(advance.Id));
        Assert.Equal(80m, movement.Amount);
        Assert.Equal(EmployeeAdvanceSettlementMethods.Cash, movement.Method);

        // القيد مرحّل ومتوازن، ويظهر في الأستاذ باسم الموظف (سطر التسوية) — 0226.
        await using var connection = await _db.Factory.OpenAsync();
        var entry = await connection.QuerySingleAsync<(string Status, decimal Debit, decimal Credit)>(
            "SELECT status AS Status, total_debit AS Debit, total_credit AS Credit " +
            "FROM journal_entries WHERE id = @id",
            new { id = settlement.JournalEntryId!.Value });
        Assert.Equal("posted", entry.Status);
        Assert.Equal(80m, entry.Debit);
        Assert.Equal(80m, entry.Credit);

        var ledger = await _db.AccountingReports().LedgerAsync(actor, new LedgerRequest
        {
            AccountId = chart["5300"].Id, BranchId = branch,
            From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30),
            IncludeChildren = false
        });
        var creditRow = ledger.Rows.Single(r => r.Credit == 80m);
        Assert.Equal("موظف السلفة", creditRow.EmployeeName);
    }


    [Fact]
    public async Task Payroll_settlement_supports_installment_plan()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.PayrollDeductionsPayable,
            chart["2210"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S2", "فرع تقسيط السلفة");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T2", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E2", "موظف التقسيط",
            chart["5300"].Id);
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
        Assert.Equal(3, plan.Count);
        Assert.Equal(300m, plan.Sum(p => p.Amount));
        Assert.Equal(new DateTime(2026, 8, 1), plan[2].DueDate);

        var first = plan[0];
        // «ضمن المرتب»: التسوية تُربط ببند مرتب (طبيعته + حسابه)، **ولا يُنشأ أي قيد** قبل ترحيل المرتب — 0236.
        var payrollRunId = Guid.CreateVersion7();
        var payrollItemId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO payroll_runs
                    (id, status, salary_from, salary_to, variables_from, variables_to)
                VALUES (@id, 'approved', '2026-06-01', '2026-06-30', '2026-06-01', '2026-06-30')
                """, new { id = payrollRunId });
            await c.ExecuteAsync("""
                INSERT INTO payroll_items (id, code, name_ar, category_code, nature, account_id)
                VALUES (@id, 'ADS-DED-2', 'خصم سلف الموظفين', 'deduction', 'deduction', @account)
                """, new { id = payrollItemId, account = chart["2210"].Id });
        }

        var payrollSettlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            AdvanceId = advance.Id, InstallmentId = first.Id, Amount = first.Amount,
            Method = EmployeeAdvanceSettlementMethods.Payroll,
            PayrollRunId = payrollRunId, PayrollItemId = payrollItemId,
            SettleDate = new DateTime(2026, 6, 1)
        }, actor.UserId);

        // لا قيد إطلاقًا قبل ترحيل دورة المرتبات.
        Assert.Null(payrollSettlement.JournalEntryId);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            Assert.Equal(0, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::int FROM journal_entries " +
                "WHERE source_type = 'employee_advance_settlement' AND source_id = @id",
                new { id = payrollSettlement.Id }));
        }

        var installments = await repo.ListInstallmentsAsync(advance.Id);
        Assert.Equal("paid", installments[0].Status);
        Assert.Equal("open", installments[1].Status);
        Assert.Equal(200m, installments.Sum(i => i.RemainingAmount));

        // ترحيل المرتب ⇒ يُنشأ القيد ويُرحَّل تلقائيًا: خصم ⇒ مدين حساب البند / دائن حساب الموظف.
        await repo.PostPendingPayrollSettlementsAsync(payrollRunId, actor.UserId);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var entryId = await c.ExecuteScalarAsync<Guid?>(
                "SELECT journal_entry_id FROM employee_advance_settlements WHERE id = @id",
                new { id = payrollSettlement.Id });
            Assert.NotNull(entryId);
            var entry = await c.QuerySingleAsync<(string Status, decimal Debit, decimal Credit)>(
                "SELECT status AS Status, total_debit AS Debit, total_credit AS Credit " +
                "FROM journal_entries WHERE id = @id", new { id = entryId });
            Assert.Equal("posted", entry.Status);
            Assert.Equal(100m, entry.Debit);
            Assert.Equal(100m, entry.Credit);
            var lines = (await c.QueryAsync<(Guid AccountId, decimal Debit, decimal Credit)>(
                "SELECT account_id AS AccountId, debit AS Debit, credit AS Credit " +
                "FROM journal_entry_lines WHERE entry_id = @id ORDER BY line_no",
                new { id = entryId })).ToList();
            Assert.Equal(2, lines.Count);
            Assert.Equal(chart["2210"].Id, lines[0].AccountId);
            Assert.Equal(100m, lines[0].Debit);
            Assert.Equal(chart["5300"].Id, lines[1].AccountId);
            Assert.Equal(100m, lines[1].Credit);
        }

        var row = Assert.Single(await repo.ListDetailedAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch
        }));
        Assert.Equal(100m, row.PaidAmount);
        Assert.Equal(1, row.PaidInstallments);
        Assert.Equal(3, row.InstallmentsCount);
    }


    [Fact]
    public async Task Linked_postings_pull_employee_treatment_and_advances_accounts()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeAdvances,
            chart["5100"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S3", "فرع التسجيلات المربوطة");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E3", "موظف العلاج",
            chart["5410"].Id);

        // تسجيل على حساب تحميل الجلسة العلاجية الخاص بالموظف + تسجيل على حساب السلف العام.
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 4, 5), chart["5410"].Id,
            chart["1101"].Id, 90);
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 4, 6), chart["5100"].Id,
            chart["1101"].Id, 70);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeAdvances,
            chart["5100"].Id);

        var repo = new EmployeeAdvanceRepository(_db.Factory);
        var filter = new EmployeeAdvanceFilter
        {
            BranchId = branch, From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30)
        };
        var postings = await repo.ListLinkedPostingsAsync(filter);
        Assert.Equal(2, postings.Count);

        var treatment = Assert.Single(postings.Where(p =>
            p.Kind == EmployeeAdvancePostingKinds.TreatmentAccount));
        Assert.Equal(employeeId, treatment.EmployeeId);
        Assert.Equal("موظف العلاج", treatment.EmployeeName);
        Assert.Equal(90m, treatment.Debit);
        Assert.Equal(0m, treatment.SettledAmount);

        var advances = Assert.Single(postings.Where(p =>
            p.Kind == EmployeeAdvancePostingKinds.AdvancesAccount));
        Assert.Null(advances.EmployeeId);
        Assert.Equal(70m, advances.Debit);

        // تسوية جزئية على تسجيل حساب العلاج تُنقص المتاح وتُبقي السطر ظاهرًا.
        await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            SourceLineId = treatment.LineId, Amount = 40,
            Method = EmployeeAdvanceSettlementMethods.Account, OffsetAccountId = chart["1101"].Id,
            SettleDate = new DateTime(2026, 4, 25)
        }, actor.UserId);

        var after = await repo.ListLinkedPostingsAsync(filter);
        var treatmentAfter = Assert.Single(after.Where(p =>
            p.Kind == EmployeeAdvancePostingKinds.TreatmentAccount));
        Assert.Equal(40m, treatmentAfter.SettledAmount);
        Assert.Equal(90m, treatmentAfter.Debit);
    }

    [Fact]
    public async Task Settling_more_than_remaining_is_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S4", "فرع تجاوز التسوية");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T4", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E4", "موظف التجاوز",
            chart["5300"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 50,
            DocDate = new DateTime(2026, 4, 10)
        }, actor.UserId);

        await Assert.ThrowsAsync<Ubp.Core.Results.ValidationAppException>(() => repo.SettleAsync(
            new EmployeeAdvanceSettlementInput
            {
                AdvanceId = advance.Id, Amount = 60,
                Method = EmployeeAdvanceSettlementMethods.Cash, TreasuryId = treasury,
                SettleDate = new DateTime(2026, 4, 12)
            }, actor.UserId));
    }

}
