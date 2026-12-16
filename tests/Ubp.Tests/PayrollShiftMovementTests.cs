using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// أثر دفعات المرتبات على الشفت (0309): كل خزينة تُخصم بدفعاتها وحدها — النقدي
/// (قيد مؤجَّل مربوط بالشفت ببوابة الشفت) وغير النقدي (قيد مُرحَّل بلا شفت داخل نافذة
/// الشفت) — ويظهر سطر «مرتبات مدفوعة» لكل خزينة وطريقة، بلا خصم مزدوج من القيد والسجل.
/// </summary>
public sealed class PayrollShiftMovementTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollShiftMovementTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid CashTreasury, Guid BankTreasury,
        Guid RunId, Guid CashEmployee, Guid BankEmployee, Guid ShiftId,
        Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("PS-B-" + suffix, "فرع مرتبات الشفت " + suffix);

        var cashTreasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(cashTreasury, new TreasuryInput
        {
            BranchId = branch, Code = "PS-T-C-" + suffix, NameAr = "خزينة نقدية",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var bankTreasury = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(bankTreasury, new TreasuryInput
        {
            BranchId = branch, Code = "PS-T-B-" + suffix, NameAr = "خزينة بنكية",
            TreasuryType = TreasuryTypes.Bank, AccountId = chart["1102"].Id
        }, actor.UserId);

        var cashMethod = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(cashMethod, new TreasuryMethodInput
        {
            TreasuryId = cashTreasury, Code = "CASH", NameAr = "نقدي",
            MethodType = PaymentMethodTypes.Cash
        }, actor.UserId);
        var bankMethod = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(bankMethod, new TreasuryMethodInput
        {
            TreasuryId = bankTreasury, Code = "BANK", NameAr = "تحويل بنكي",
            MethodType = PaymentMethodTypes.Transfer
        }, actor.UserId);

        var shiftId = Guid.CreateVersion7();
        await _db.TreasuryRepo.OpenShiftAsync(shiftId,
            new ShiftInput { BranchId = branch, NormalShift = true }, actor.UserId);

        var cashEmployee = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(cashEmployee, new EmployeeInput
        { Code = "PS-E-1-" + suffix, NameAr = "موظف نقدي", BranchId = branch }, actor.UserId);
        var bankEmployee = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(bankEmployee, new EmployeeInput
        { Code = "PS-E-2-" + suffix, NameAr = "موظف بنكي", BranchId = branch }, actor.UserId);

        var runId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs (id, status, branch_id, salary_from, salary_to,
                variables_from, variables_to, expected_payment_date)
            VALUES (@runId, 'posted', @branch, @from, @to, @from, @to, @to)
            """, new { runId, branch, from = new DateTime(2026, 12, 1),
                to = new DateTime(2026, 12, 31) });

        return new Fixture(branch, cashTreasury, bankTreasury, runId, cashEmployee,
            bankEmployee, shiftId, chart);
    }

    /// <summary>صرف دفعة مرتب من خزينة بطريقتها — نفس مسار الصرف (سجل الدفعة + قيدها).</summary>
    private async Task PayAsync(Fixture f, Guid employeeId, Guid treasuryId, string methodCode,
        decimal amount, string treasuryType, Guid creditAccount, int keySuffix)
    {
        var actor = await _db.AdminActorAsync();
        var runs = new PayrollRunRepository(_db.Factory);
        var posting = new PayrollPaymentPostingRepository(_db.Factory);
        var paymentId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var stored = await runs.AddPaymentAsync(connection, tx, new PayrollPayment
        {
            Id = paymentId, PayrollRunId = f.RunId, EmployeeId = employeeId,
            PaymentMethodCode = methodCode, Amount = amount, CurrencyCode = "EGP",
            Status = "paid", TreasuryId = treasuryId, PaidAt = DateTime.Today,
            IdempotencyKey = $"pshift:{f.RunId:N}:{keySuffix}"
        });
        Assert.Equal(paymentId, stored);
        var entryId = await posting.CreatePaymentEntryAsync(connection, tx,
            new PayrollPaymentEntryInput(paymentId, f.Branch, DateTime.Today,
                $"PAYROLL-PAY-{f.RunId:N}", $"Payroll payment / {employeeId}",
                f.Chart["2210"].Id, creditAccount, amount, treasuryType), actor.UserId);
        await runs.SetPaymentJournalAsync(connection, tx, paymentId, entryId);
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Cash_and_bank_payroll_payments_reduce_their_own_treasury_only()
    {
        var f = await SetupAsync("1");

        await PayAsync(f, f.CashEmployee, f.CashTreasury, "CASH", 1000m, TreasuryTypes.Cash,
            f.Chart["1101"].Id, 1);
        await PayAsync(f, f.BankEmployee, f.BankTreasury, "BANK", 700m, TreasuryTypes.Bank,
            f.Chart["1102"].Id, 2);

        var report = await _db.TreasuryRepo.GetShiftReportAsync(f.ShiftId);

        var cash = Assert.Single(report.CashCounts, c => c.TreasuryId == f.CashTreasury);
        var bank = Assert.Single(report.CashCounts, c => c.TreasuryId == f.BankTreasury);
        // كل خزينة تُخصم بدفعتها وحدها: لا خلط بين النقدي والبنكي.
        Assert.Equal(-1000m, cash.Movement);
        Assert.Equal(cash.OpeningCash - 1000m, cash.ExpectedCash);
        Assert.Equal(-700m, bank.Movement);
        Assert.Equal(bank.OpeningCash - 700m, bank.ExpectedCash);

        // سطر «مرتبات مدفوعة» لكل خزينة وطريقة، بالمبلغ مرة واحدة.
        var payrollLines = report.Expenses
            .Where(e => e.Description.Contains("مرتبات مدفوعة")).ToList();
        Assert.Equal(2, payrollLines.Count);
        var cashLine = Assert.Single(payrollLines, l => l.TreasuryCode == "PS-T-C-1");
        Assert.Equal(1000m, cashLine.Amount);
        Assert.Contains("نقدي", cashLine.Description);
        var bankLine = Assert.Single(payrollLines, l => l.TreasuryCode == "PS-T-B-1");
        Assert.Equal(700m, bankLine.Amount);
        Assert.Contains("تحويل بنكي", bankLine.Description);

        // لا خصم مزدوج: دفعة المرتب ليست سند صرف ولا مصروفاً تشغيلياً، فمجموع سطور
        // المصروفات المرتبطة بالمرتبات = مبلغ الدفعتين مرة واحدة فقط.
        Assert.Equal(1700m, payrollLines.Sum(l => l.Amount));
        await using var connection = await _db.Factory.OpenAsync();
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM vouchers WHERE branch_id = @branch",
            new { branch = f.Branch }));
    }

    [Fact]
    public async Task Payroll_payments_outside_the_shift_window_do_not_affect_it()
    {
        var f = await SetupAsync("2");

        // دفعة قديمة (قبل فتح الشفت) بلا شفت: لا تُخصم من هذا الشفت.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                INSERT INTO payroll_payments (id, payroll_run_id, employee_id, payment_method_code,
                    amount, currency_code, status, treasury_id, paid_at, idempotency_key, created_at)
                VALUES (@id, @runId, @employeeId, 'CASH', 500, 'EGP', 'paid', @treasuryId,
                        now() - interval '3 days', @key, now() - interval '3 days')
                """, new { id = Guid.CreateVersion7(), runId = f.RunId,
                    employeeId = f.CashEmployee, treasuryId = f.CashTreasury,
                    key = $"pshift:old:{Guid.NewGuid():N}" });
        }

        var report = await _db.TreasuryRepo.GetShiftReportAsync(f.ShiftId);

        var cash = Assert.Single(report.CashCounts, c => c.TreasuryId == f.CashTreasury);
        Assert.Equal(0m, cash.Movement);
        Assert.DoesNotContain(report.Expenses, e => e.Description.Contains("مرتبات مدفوعة"));
    }
}
