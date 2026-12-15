using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// فحص مستحقات الخصم لموظف غير محسوب في الدورة: قسط سلفة وجلسة موظف
/// وعلاج وجزاء، تنبيه لكل مستحق بالاسم والمبلغ وتاريخ الاستحقاق
/// والنوع في ملاحظات الدورة، بلا منع اعتماد.
/// </summary>
public sealed class PayrollDueDeductionCheckDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollDueDeductionCheckDbTests(TestDb db) => _db = db;

    private PayrollRunCalculationService RunService()
    {
        var config = new PayrollConfigurationRepository(_db.Factory);
        var calculator = new PayrollEmployeeCalculator(
            new PayrollCalculationOrchestrator(new PayrollExpressionEvaluator(),
                new PayrollFormulaService()),
            new PayrollCalculationEngines(), new PayrollExpressionEvaluator());
        var providers = new PayrollDataProviderService(
            new IPayrollDataProvider[]
            {
                new BookingsPayrollDataProvider(_db.Factory),
                new BookingLinesPayrollDataProvider(_db.Factory),
                new ExecutionPayrollDataProvider(_db.Factory),
                new MeterAdjustmentPayrollDataProvider(_db.Factory)
            }, config);
        var settings = new SettingsService(new SettingsRepository(_db.Factory),
            new AuditRepository(_db.Factory),
            new PermissionService(new PermissionRepository(_db.Factory), _db.Cache), _db.Cache);
        return new PayrollRunCalculationService(
            new PayrollRunRepository(_db.Factory),
            new PayrollFoundationRepository(_db.Factory), config,
            new PayrollOperationsRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory),
            new PayrollOpeningBalanceRepository(_db.Factory),
            new EmployeeRepository(_db.Factory), calculator,
            new PayrollAllocationService(new PayrollAllocationRepository(_db.Factory)),
            new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))),
            new EmployeeAdvanceRepository(_db.Factory), new PayrollPolicyResolver(),
            providers, settings);
    }

    private async Task ExecAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<Guid> GuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    [Fact]
    public async Task Due_deductions_of_skipped_employee_warn_each()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("DDC", "فرع فحص المستحقات");
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "DDC-1", NameAr = "موظف غير محسوب", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var account = await GuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, account_type)
            VALUES (@id, 'DDC-ACC', 'حساب مستحقات', '/DDC-ACC/', 'asset_current')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var treasury = await GuidAsync("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@id, @branch, 'DDC-T', 'خزينة', 'cash', @account) RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, account });

        // قسط سلفة مستحق داخل فترة المتغيرات.
        var advanceId = Guid.CreateVersion7();
        await ExecAsync("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id,
                 charge_account_id, amount, status)
            VALUES (@advanceId, @branch, 'DDC-ADV', '2026-11-01', @employeeId,
                    @treasury, @account, 1000, 'posted')
            """, new { advanceId, branch, employeeId, treasury, account });
        await ExecAsync("""
            INSERT INTO employee_advance_installments
                (id, advance_id, no, due_date, amount, paid_amount, status)
            VALUES (@id, @advanceId, 1, '2026-12-10', 250, 0, 'open')
            """, new { id = Guid.CreateVersion7(), advanceId });

        // جلسة موظف مرحّلة.
        var itemRow = await _db.CreateItemAsync("DDC-SVC", "خدمة");
        await ExecAsync("""
            INSERT INTO employee_sessions
                (id, branch_id, doc_no, session_date, employee_id, employee_name,
                 item_id, item_name, unit_id, quantity, unit_price,
                 net_amount, total_amount, account_id, status)
            VALUES (@id, @branch, 'DDC-SES', '2026-12-05', @employeeId,
                    'موظف غير محسوب', @item, 'خدمة', @unit, 1, 300, 300, 300,
                    @account, 'posted')
            """, new
        {
            id = Guid.CreateVersion7(), branch, employeeId,
            item = itemRow.Id, unit = itemRow.BaseUnitId, account
        });

        // علاج وجزاء بسطري قيد مصدر.
        var journalId = await _db.JournalIdByCodeAsync("GEN");
        async Task PenaltyAsync(string kind, decimal amount, string date, string docNo)
        {
            var entryId = Guid.CreateVersion7();
            var lineId = Guid.CreateVersion7();
            await ExecAsync("""
                INSERT INTO journal_entries
                    (id, journal_id, branch_id, entry_no, entry_date, status,
                     source_type, total_debit, total_credit)
                VALUES (@entryId, @journalId, @branch, @docNo, @date::date,
                        'draft', 'manual', 0, 0)
                """, new { entryId, journalId, branch, docNo, date });
            await ExecAsync("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, debit, credit, branch_id, entry_date)
                VALUES (@lineId, @entryId, 1, @account, @amount, 0, @branch, @date::date)
                """, new { lineId, entryId, account, amount, branch, date });
            await ExecAsync("""
                INSERT INTO employee_penalties
                    (id, branch_id, doc_no, doc_date, employee_id, kind,
                     source_line_id, journal_entry_id, debit_account_id, amount)
                VALUES (@id, @branch, @docNo, @date::date, @employeeId, @kind,
                        @lineId, @entryId, @account, @amount)
                """, new
            {
                id = Guid.CreateVersion7(), branch, docNo, date, employeeId,
                kind, lineId, entryId, account, amount
            });
        }
        await PenaltyAsync("treatment", 400m, "2026-12-07", "DDC-TRT");
        await PenaltyAsync("manual", 150m, "2026-12-12", "DDC-PEN");

        // موظفة من فرع آخر وبلا ملف مرتبات أصلاً وعليها قسط مستحق:
        // خارج مرشحي الدورة تماماً، ومع ذلك يجب أن يظهر تنبيهها.
        var otherBranch = await _db.CreateBranchAsync("DDC2", "فرع آخر");
        var outsiderId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(outsiderId, new EmployeeInput
        {
            Code = "DDC-2", NameAr = "موظفة بلا ملف مرتبات", BranchId = otherBranch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var outsiderAdvanceId = Guid.CreateVersion7();
        await ExecAsync("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, treasury_id,
                 charge_account_id, amount, status)
            VALUES (@advanceId, @branch, 'DDC-ADV2', '2026-11-01', @employeeId,
                    @treasury, @account, 700, 'posted')
            """, new
        {
            advanceId = outsiderAdvanceId, branch = otherBranch,
            employeeId = outsiderId, treasury, account
        });
        await ExecAsync("""
            INSERT INTO employee_advance_installments
                (id, advance_id, no, due_date, amount, paid_amount, status)
            VALUES (@id, @advanceId, 1, '2026-12-15', 700, 0, 'open')
            """, new { id = Guid.CreateVersion7(), advanceId = outsiderAdvanceId });

        var runRepo = new PayrollRunRepository(_db.Factory);
        var runId = await runRepo.CreateAsync(new PayrollRun
        {
            Id = Guid.CreateVersion7(), Status = PayrollRunStatuses.Draft,
            RunType = PayrollRunTypes.Regular, BranchId = branch,
            SalaryFrom = new DateOnly(2026, 12, 1),
            SalaryTo = new DateOnly(2026, 12, 31),
            VariablesFrom = new DateOnly(2026, 11, 24),
            VariablesTo = new DateOnly(2026, 12, 23)
        }, actor.UserId);

        var summary = await RunService().CalculateRunAsync(
            runId, "test-due-check", null, new[] { branch });
        Assert.Equal(1, summary.SkippedCount);
        Assert.Equal(0, summary.BlockingIssueCount);

        var issues = (await runRepo.ListIssuesAsync(runId))
            .Where(x => x.Code == "PAYROLL_DUE_DEDUCTION_NOT_CALCULATED")
            .ToList();
        Assert.Equal(5, issues.Count);
        Assert.Contains(issues, x => x.Message.Contains("قسط سلفة")
            && x.Message.Contains("موظفة بلا ملف مرتبات")
            && x.Message.Contains("700.00")
            && x.Message.Contains("15/12/2026"));
        Assert.All(issues, x => Assert.Equal(
            PayrollIssueSeverities.Warning, x.Severity));
        Assert.Contains(issues, x => x.Message.Contains("قسط سلفة")
            && x.Message.Contains("موظف غير محسوب")
            && x.Message.Contains("250.00")
            && x.Message.Contains("10/12/2026"));
        Assert.Contains(issues, x => x.Message.Contains("جلسة موظف")
            && x.Message.Contains("300.00")
            && x.Message.Contains("05/12/2026"));
        Assert.Contains(issues, x => x.Message.Contains("علاج مستحق")
            && x.Message.Contains("400.00")
            && x.Message.Contains("07/12/2026"));
        Assert.Contains(issues, x => x.Message.Contains("جزاء مستحق")
            && x.Message.Contains("150.00")
            && x.Message.Contains("12/12/2026"));
    }
}
