using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PayrollPhase1FixesDbTests (تقسيم لسقف 300 سطر) — البند 7.</summary>
public sealed partial class PayrollPhase1FixesDbTests
{
    [Fact]
    public async Task SettlementRemainderPaysAfterMonthNetPaidInItsRun()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("P1-S1", "فرع التسوية النهائية");
        var employeeId = await CreateEmployeeAsync("S1", branch);
        var companyId = await StatutoryRepo().GetCompanyIdAsync();
        var termination = new DateOnly(2026, 1, 31);

        // دورة مرحّلة لشهر الإنهاء صافيها 5000 وصُرف كاملاً فيها.
        var runId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs
                (id, status, run_type, branch_id, salary_from, salary_to,
                 variables_from, variables_to, created_by)
            VALUES (@runId, 'paid', 'REGULAR', @branch, DATE '2026-01-01', DATE '2026-01-31',
                    DATE '2026-01-01', DATE '2026-01-31', @userId)
            """, new { runId, branch, userId = actor.UserId });
        await RunRepo().UpsertResultAsync(new PayrollResult
        {
            Id = Guid.CreateVersion7(), PayrollRunId = runId, EmployeeId = employeeId,
            CurrencyCode = "EGP", GrossAmount = 5000m, DeductionsAmount = 0m,
            NetAmount = 5000m, CalculationVersion = "test-p1"
        });
        await connection.ExecuteAsync("""
            INSERT INTO payroll_payments
                (id, payroll_run_id, employee_id, payment_method_code, amount, currency_code,
                 status, paid_at, idempotency_key)
            VALUES (@id, @runId, @employeeId, 'P1_TRANSFER', 5000, 'EGP', 'paid',
                    DATE '2026-02-01', @key)
            """, new
        {
            id = Guid.CreateVersion7(), runId, employeeId, key = "p1-run-pay:" + runId.ToString("N")
        });

        // تسوية معتمدة: صافي 6500 = صافي شهر 5000 + بدل إجازات 1000 + مكافأة 500.
        var settlementId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_final_settlements
                (id, company_id, employee_id, termination_date, settlement_date, status,
                 settlement_type, total_entitlements, total_deductions, net_settlement,
                 gratuity_amount, leave_payment, net_salary, includes_month_net,
                 approved_by, approved_at, created_by)
            VALUES (@settlementId, @companyId, @employeeId, @termination, @termination,
                    'approved', 'END_OF_SERVICE', 6500, 0, 6500, 500, 1000, 5000, false,
                    @userId, now(), @userId)
            """, new { settlementId, companyId, employeeId, termination, userId = actor.UserId });

        // حساب مستحق + خزينة بنكية وطريقة تحويل بحساب مقاصة.
        var chart = await _db.SeedAccountingAsync();
        var accounts = new[] { chart["2250"].Id, chart["1101"].Id };
        await new AccountingSettingsRepository(_db.Factory)
            .SetDefaultAsync(PostingKeys.PayrollPayable, accounts[0], actor.UserId);
        var treasuryId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@treasuryId, @branch, 'P1-BANK', 'بنك مرحلة أولى', 'bank', @accountId)
            """, new { treasuryId, branch, accountId = accounts[1] });
        await connection.ExecuteAsync("""
            INSERT INTO treasury_methods
                (id, treasury_id, code, name_ar, method_type, clearing_account_id)
            VALUES (@id, @treasuryId, 'P1_TRANSFER', 'تحويل مرحلة أولى', 'transfer', @accountId)
            """, new { id = Guid.CreateVersion7(), treasuryId, accountId = accounts[1] });

        // الصرف يفتح للمتبقي فقط: 6500 − 5000 = 1500، بلا صرف مزدوج للشهر.
        var paymentId = await SettlementService().PaySettlementAsync(
            settlementId, "P1_TRANSFER", actor, new DateTime(2026, 2, 2));
        var paid = await connection.ExecuteScalarAsync<decimal>(
            "SELECT amount FROM payroll_payments WHERE id = @paymentId", new { paymentId });
        Assert.Equal(1500m, paid);
        var paidAt = await connection.ExecuteScalarAsync<DateTime?>(
            "SELECT paid_at FROM payroll_final_settlements WHERE id = @settlementId",
            new { settlementId });
        Assert.NotNull(paidAt);
    }
}
