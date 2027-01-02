using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من CashAvailabilityDetailTests — العدّ السابق وما بين
/// الشفتات، وصلاحية التفصيل ونطاق فرعه.</summary>
public sealed partial class CashAvailabilityDetailTests
{
    /// <summary>
    /// بعد عدّ شفت مقفول: أول المدة العدّ نفسه وحركة ما بين الشفتات
    /// (قيد وسند وتسليم وسلفة وتسوية) ومسودة قديمة مخصومة ضمناً في
    /// العدّ لا تظهر ثانية، والجديدة وحدها تحجز.
    /// </summary>
    [Fact]
    public async Task Counted_opening_between_shifts_and_drafts_close()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("3");
        var cash = f.Chart["1101"].Id;
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 1000);
        var shifts = _db.TreasuryService();
        var first = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await InsertVoucherAsync(f, "CCD-V-3A0", 1000);
        await DraftExpenseAsync(actor, f, 40);
        await shifts.CloseShiftAsync(actor, first.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 960 } });

        // حركة بين الإغلاق والفتح التالي.
        await _db.PostBalancedEntryAsync(f.Branch, DateTime.Today,
            cash, f.Chart["4100"].Id, 500);
        await InsertVoucherAsync(f, "CCD-V-3", 200);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "CCD-E-3", NameAr = "موظف تفصيل" }, actor.UserId);
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                INSERT INTO cash_handovers (id, branch_id, treasury_id,
                    clearing_account_id, amount, commission_amount, doc_date)
                VALUES (@id, @branch, @treasury, @account, 50, 5, CURRENT_DATE);
                INSERT INTO employee_advances (id, branch_id, doc_no, doc_date,
                    employee_id, treasury_id, charge_account_id, amount, status)
                VALUES (@advanceId, @branch, 'CCD-ADV-3', CURRENT_DATE,
                    @employeeId, @treasury, @account, 70, 'posted');
                INSERT INTO treasury_clearing_settlements (id, branch_id,
                    treasury_id, clearing_account_id, amount, doc_date, reference)
                VALUES (@settlementId, @branch, @treasury, @account, 80,
                    CURRENT_DATE, 'CCD-SET-3');
                """, new
            {
                id = Guid.CreateVersion7(), advanceId = Guid.CreateVersion7(),
                settlementId = Guid.CreateVersion7(), branch = f.Branch,
                treasury = f.TreasuryId, account = f.Chart["4100"].Id, employeeId
            });
        }
        await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await DraftExpenseAsync(actor, f, 60);

        var branches = await shifts.CheckCashAvailabilityAsync(actor);
        var check = branches.Single(b => b.BranchId == f.Branch)
            .Treasuries.Single(t => t.TreasuryId == f.TreasuryId);
        Assert.Equal(1615m, check.Opening);
        Assert.Equal(1555m, check.Available);

        var counted = await DetailAsync(actor, f,
            "treasury.cash_check.opening_counted");
        AssertCloses(counted, 960m);
        Assert.Equal("treasury.cash_check.doc.shift_count",
            Assert.Single(counted.Lines).DocumentKey);

        var between = await DetailAsync(actor, f,
            "treasury.cash_check.opening_between");
        AssertCloses(between, 655m);
        Assert.Equal(5, between.Lines.Count);

        var opening = await DetailAsync(actor, f, CashAvailabilityKeys.OpeningTotal);
        AssertCloses(opening, 1615m);
        Assert.Equal(2, opening.Lines.Count);

        var expenses = await DetailAsync(actor, f,
            "treasury.cash_check.draft_expenses");
        AssertCloses(expenses, -60m);
        Assert.Single(expenses.Lines);

        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.shift_movement"), 0m);
        AssertCloses(await DetailAsync(actor, f,
            "treasury.cash_check.journal_movement"), 0m);
        AssertCloses(await DetailAsync(actor, f, CashAvailabilityKeys.Closing),
            1555m);
    }

    /// <summary>التفصيل بنفس صلاحية الفحص ونطاق فروعه، محمياً من الخادم.</summary>
    [Fact]
    public async Task Detail_requires_check_permission_and_branch_scope()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("4");
        var nobody = new ActorContext
        {
            UserId = Guid.CreateVersion7(), Username = "nobody",
            Name = "بلا صلاحية", IsAdmin = false, IsSuperAdmin = false,
            Language = "ar", AllowedBranchIds = Array.Empty<Guid>(),
            TraceId = "test-trace"
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            DetailAsync(nobody, f, CashAvailabilityKeys.Closing));

        // ممنوح صلاحية الفحص على فرع آخر: فرع هذا الفحص خارج نطاقه.
        var otherBranch = await _db.CreateBranchAsync("CCD-B-4X", "فرع آخر");
        var userId = await _db.CreateUserAsync("ccd-user-4", "Test-User!2026",
            new[] { otherBranch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "CCD-R-4" });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        await connection.ExecuteAsync("""
            INSERT INTO role_permissions (role_id, screen_code, action_code,
                is_allowed, scope)
            VALUES (@roleId, @screen, @action, true, 1)
            """, new
        {
            roleId, screen = ScreenCodes.TreasuryShifts,
            action = ActionCodes.CheckCashAvailability
        });
        var scoped = new ActorContext
        {
            UserId = userId, Username = "ccd-user-4", IsAdmin = false,
            IsSuperAdmin = false, Language = "ar",
            CurrentBranchId = otherBranch,
            AllowedBranchIds = new[] { otherBranch },
            AllBranchIds = new[] { otherBranch }, TraceId = "test-trace"
        };
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            DetailAsync(scoped, f, CashAvailabilityKeys.Closing));
        // وخزينة فرع آخر غير ظاهرة لفرعه أصلاً فلا تفصيل لها عنده.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.TreasuryService().CashAvailabilityDetailAsync(
                scoped, otherBranch, f.TreasuryId, CashAvailabilityKeys.Closing));
    }
}
