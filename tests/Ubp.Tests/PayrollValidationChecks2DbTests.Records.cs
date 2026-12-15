using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>تحققات السجلات والمسودات في 0304: 6 و7 و8 و11 و12 و14.</summary>
public sealed partial class PayrollValidationChecks2DbTests
{
    [Fact]
    public async Task Duplicate_adjustment_installment_and_hourly_checks()
    {
        try
        {
            var seed = await SeedAsync("V2C");
            var run = Run(seed.BranchId, 3);
            await InsertRunAsync(run);
            await InsertResultAsync(run.Id, seed.EmployeeId, 3000, 0, 3000);
            var actor = await _db.AdminActorAsync();

            // 6) نفس التليفون لموظف في فرع آخر.
            var otherBranch = await _db.CreateBranchAsync("V2C2", "فرع آخر V2C");
            var duplicateId = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(duplicateId, new EmployeeInput
            {
                Code = "V2C-9", NameAr = "شخص آخر V2C", BranchId = otherBranch,
                HireDate = new DateTime(2025, 1, 1), IsActive = true,
                Phone = "01001234567"
            }, actor.UserId);
            await SqlAsync("UPDATE employees SET phone = '0100 123 4567' WHERE id = @id",
                new { id = seed.EmployeeId });

            // 7) تسوية معتمدة بلا بند + 8) تسوية دخلت دورتين.
            await SqlAsync("""
                INSERT INTO payroll_adjustments
                    (id, employee_id, payroll_item_id, amount, effective_date,
                     status, reason)
                VALUES (@id, @employee, NULL, 400, '2026-03-15', 'approved',
                        'تسوية بلا بند')
                """, new { id = Guid.CreateVersion7(), employee = seed.EmployeeId });
            var adjustmentId = Guid.CreateVersion7();
            var otherRun = Run(seed.BranchId, 2);
            otherRun.SalaryTo = new DateOnly(2026, 2, 28);
            otherRun.VariablesTo = otherRun.SalaryTo;
            await InsertRunAsync(otherRun, "approved");
            await SqlAsync("""
                INSERT INTO payroll_adjustments
                    (id, employee_id, payroll_item_id, amount, effective_date,
                     status, reason, calculated_in_run_id)
                VALUES (@id, @employee, NULL, 250, '2026-03-16', 'calculated',
                        'تسوية مكررة', @run)
                """, new { id = adjustmentId, employee = seed.EmployeeId, run = run.Id });
            await SqlAsync("""
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_name, payroll_run_id)
                VALUES (@id, 'calculated', 'engine', @run),
                       (@id, 'calculated', 'engine', @other)
                """, new { id = adjustmentId, run = run.Id, other = otherRun.Id });

            // 11) قسط سلفة مستحق لم يدخل الدورة.
            var account = await SqlGuidAsync("""
                INSERT INTO accounts (id, code, name_ar, path, account_type)
                VALUES (@id, 'V2C-ACC', 'حساب تحقق', '/V2C-ACC/', 'asset_current')
                RETURNING id
                """, new { id = Guid.CreateVersion7() });
            var treasury = await SqlGuidAsync("""
                INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type,
                    account_id)
                VALUES (@id, @branch, 'V2C-T', 'خزينة تحقق', 'cash', @account)
                RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch = seed.BranchId, account
            });
            var advanceId = Guid.CreateVersion7();
            await SqlAsync("""
                INSERT INTO employee_advances
                    (id, branch_id, doc_no, doc_date, employee_id, treasury_id,
                     charge_account_id, amount, status)
                VALUES (@id, @branch, 'V2C-ADV', '2026-02-01', @employee,
                        @treasury, @account, 1000, 'posted')
                """, new
            {
                id = advanceId, branch = seed.BranchId,
                employee = seed.EmployeeId, treasury, account
            });
            await SqlAsync("""
                INSERT INTO employee_advance_installments
                    (id, advance_id, no, due_date, amount, paid_amount, status)
                VALUES (@id, @advance, 1, '2026-03-10', 300, 0, 'open')
                """, new { id = Guid.CreateVersion7(), advance = advanceId });

            // 12) بند بالساعة مفعّل بلا سعر ساعة صريح، مع ساعات حضور.
            var hourlyItem = await PayrollItemAsync("V2C_HOURLY", "أجر بالساعة");
            await SqlAsync("""
                INSERT INTO payroll_formulas (id, code, name_ar, expression)
                VALUES (@id, 'V2C_HOURLY_F', 'معادلة ساعة',
                        'WORKED_HOURS * HOURLY_RATE')
                ON CONFLICT (code) DO NOTHING
                """, new { id = Guid.CreateVersion7() });
            await SqlAsync("""
                INSERT INTO payroll_item_versions
                    (id, payroll_item_id, effective_from, calculation_type,
                     formula_code, is_approved)
                VALUES (@id, @item, '2026-01-01', 'formula', 'V2C_HOURLY_F', true)
                """, new { id = Guid.CreateVersion7(), item = hourlyItem });
            await SqlAsync("""
                INSERT INTO payroll_employee_items
                    (id, employee_id, payroll_item_id, is_active, amount)
                VALUES (@id, @employee, @item, true, 0)
                """, new
            {
                id = Guid.CreateVersion7(), employee = seed.EmployeeId, item = hourlyItem
            });
            await SqlAsync("""
                INSERT INTO attendance_daily (id, employee_id, work_date,
                    worked_hours, check_in, check_out, status)
                VALUES (@id, @employee, '2026-03-05', 8, '09:00', '17:00',
                        'processed')
                """, new { id = Guid.CreateVersion7(), employee = seed.EmployeeId });

            await EnableAsync(PayrollCheckCodes.DuplicateEmployeeRecord);
            await EnableAsync(PayrollCheckCodes.ApprovedAdjustmentWithoutItem);
            await EnableAsync(PayrollCheckCodes.AdjustmentInMultipleRuns);
            await EnableAsync(PayrollCheckCodes.DueLoanInstallmentNotInRun);
            await EnableAsync(PayrollCheckCodes.HourlyEmployeeMissingRateOrHours);
            var findings = await Service().RunPreApprovalChecksAsync(run);

            var duplicate = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.DuplicateEmployeeRecord);
            Assert.Contains("نفس رقم التليفون", duplicate.Message);
            Assert.Contains("010***67", duplicate.Message);
            var noItem = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.ApprovedAdjustmentWithoutItem);
            Assert.Contains("650.00", noItem.Message); // 400 معتمدة + 250 محسوبة في الدورة
            var multiple = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.AdjustmentInMultipleRuns);
            Assert.Contains("250.00", multiple.Message);
            Assert.Contains("2 دورات", multiple.Message);
            var installment = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.DueLoanInstallmentNotInRun);
            Assert.Contains("300.00", installment.Message);
            Assert.Contains("10/03/2026", installment.Message);
            var hourly = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.HourlyEmployeeMissingRateOrHours);
            Assert.Contains("أجر بالساعة", hourly.Message);
            Assert.Contains("سعر ساعة", hourly.Message);
        }
        finally { await DisableAllAsync(); }
    }

    [Fact]
    public async Task Drafts_check_lists_each_type_and_issues_store_both_languages()
    {
        try
        {
            var seed = await SeedAsync("V2D");
            var run = Run(seed.BranchId, 3);
            await InsertRunAsync(run);
            var account = await SqlGuidAsync("""
                INSERT INTO accounts (id, code, name_ar, path, account_type)
                VALUES (@id, 'V2D-ACC', 'حساب مسودات', '/V2D-ACC/', 'asset_current')
                RETURNING id
                """, new { id = Guid.CreateVersion7() });
            var treasury = await SqlGuidAsync("""
                INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type,
                    account_id)
                VALUES (@id, @branch, 'V2D-T', 'خزينة مسودات', 'cash', @account)
                RETURNING id
                """, new
            {
                id = Guid.CreateVersion7(), branch = seed.BranchId, account
            });
            var actor = await _db.AdminActorAsync();
            // شفت مفتوح + شفت مقفل غير معتمد المراجعة.
            await SqlAsync("""
                INSERT INTO cashier_shifts
                    (id, branch_id, treasury_id, user_id, code, opened_at,
                     expected_cash, status, review_status)
                VALUES (@id, @branch, @treasury, @user, 'V2D-S1',
                        '2026-03-10 09:00', 700, 'open', 'none'),
                       (@id2, @branch, @treasury, @user, 'V2D-S2',
                        '2026-03-09 09:00', 900, 'closed', 'pending')
                """, new
            {
                id = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                branch = seed.BranchId, treasury, user = actor.UserId
            });
            await SqlAsync("""
                UPDATE cashier_shifts SET closed_at = '2026-03-09 17:00'
                WHERE code = 'V2D-S2'
                """, new { });
            // قيد مسودة + سلفة مسودة + تسوية مسودة + إجازة معلقة.
            var journalId = await _db.JournalIdByCodeAsync("GEN");
            await SqlAsync("""
                INSERT INTO journal_entries
                    (id, journal_id, branch_id, entry_no, entry_date, status,
                     source_type, total_debit, total_credit)
                VALUES (@id, @journal, @branch, 'V2D-J1', '2026-03-10',
                        'draft', 'manual', 550, 550)
                """, new
            {
                id = Guid.CreateVersion7(), journal = journalId, branch = seed.BranchId
            });
            await SqlAsync("""
                INSERT INTO employee_advances
                    (id, branch_id, doc_no, doc_date, employee_id, treasury_id,
                     charge_account_id, amount, status)
                VALUES (@id, @branch, 'V2D-ADV', '2026-03-10', @employee,
                        @treasury, @account, 800, 'draft')
                """, new
            {
                id = Guid.CreateVersion7(), branch = seed.BranchId,
                employee = seed.EmployeeId, treasury, account
            });
            await SqlAsync("""
                INSERT INTO payroll_adjustments
                    (id, employee_id, amount, effective_date, status, reason)
                VALUES (@id, @employee, 200, '2026-03-12', 'draft', 'مسودة')
                """, new { id = Guid.CreateVersion7(), employee = seed.EmployeeId });
            await SqlAsync("""
                INSERT INTO leave_requests
                    (id, employee_id, leave_type_code, from_date, to_date, days,
                     status)
                VALUES (@id, @employee, 'annual', '2026-03-15', '2026-03-17',
                        3, 'pending')
                """, new { id = Guid.CreateVersion7(), employee = seed.EmployeeId });
            // جلسة موظف مسودة + تحميل مسودة.
            var item = await _db.CreateItemAsync("V2D-SVC", "خدمة مسودة");
            await SqlAsync("""
                INSERT INTO employee_sessions
                    (id, branch_id, doc_no, session_date, employee_id,
                     employee_name, item_id, item_name, unit_id, quantity,
                     unit_price, net_amount, total_amount, account_id, status)
                VALUES (@id, @branch, 'V2D-SES', '2026-03-10', @employee,
                        'موظف تحقق', @item, 'خدمة مسودة', @unit, 1, 350, 350,
                        350, @account, 'draft')
                """, new
            {
                id = Guid.CreateVersion7(), branch = seed.BranchId,
                employee = seed.EmployeeId, item = item.Id,
                unit = item.BaseUnitId, account
            });
            var execution = await ExecutionAsync(seed, "V2D-IT",
                new DateOnly(2026, 3, 10), 600m);
            var shiftId = await SqlGuidAsync(
                "SELECT id FROM cashier_shifts WHERE code = 'V2D-S1'", new { });
            await SqlAsync("""
                INSERT INTO booking_charges
                    (id, branch_id, shift_id, booking_id, customer_id, doc_no,
                     doc_date, charge_kind, employee_id, employee_name,
                     employee_charge_type, debit_account_id, credit_account_id,
                     amount, status)
                VALUES (@id, @branch, @shift, @booking, @customer, 'V2D-CH1',
                        '2026-03-10', 'employee', @employee, 'موظف تحقق',
                        'penalty', @account, @account, 600, 'draft')
                """, new
            {
                id = Guid.CreateVersion7(), branch = seed.BranchId, shift = shiftId,
                booking = execution.BookingId, customer = seed.CustomerId,
                employee = seed.EmployeeId, account
            });

            await EnableAsync(PayrollCheckCodes.UnapprovedDraftsAffectingPayroll, 0m);
            var findings = await Service().RunPreApprovalChecksAsync(run);
            var drafts = findings.Where(f =>
                f.CheckCode == PayrollCheckCodes.UnapprovedDraftsAffectingPayroll)
                .ToList();
            Assert.Equal(8, drafts.Count);
            Assert.Contains(drafts, f => f.Message.Contains("شفتات مفتوحة")
                && f.Message.Contains("700.00"));
            Assert.Contains(drafts, f => f.Message.Contains("قيود يومية مسودة")
                && f.Message.Contains("550.00"));
            Assert.Contains(drafts, f => f.Message.Contains("إجازات معلقة")
                && f.Message.Contains("3.00"));
            Assert.All(drafts, f =>
                Assert.False(string.IsNullOrWhiteSpace(f.MessageEn)));

            // الحفظ على الدورة بالنصين والعرض بلغة الواجهة.
            await Service().RecordFindingsAsync(run.Id, drafts);
            var issues = await new PayrollRunRepository(_db.Factory)
                .ListIssuesAsync(run.Id);
            Assert.Equal(8, issues.Count);
            Assert.All(issues, issue =>
            {
                Assert.False(string.IsNullOrWhiteSpace(issue.MessageEn));
                Assert.Equal(issue.Message, issue.DisplayMessage(english: false));
                Assert.Equal(issue.MessageEn, issue.DisplayMessage(english: true));
            });
        }
        finally { await DisableAllAsync(); }
    }
}
