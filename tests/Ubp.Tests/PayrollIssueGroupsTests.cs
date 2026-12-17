using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ملاحظات دورة المرتبات (0311): تاب لكل نوع نشاط باسم عربي مقروء، والملاحظة تُغلق
/// بموافقة أو تجاوز، والإحصاء (إجمالي/مفتوح/مغلق) يتبع الحالة.
/// </summary>
public sealed class PayrollIssueGroupsTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PayrollIssueGroupsTests(TestDb db) => _db = db;

    private static PayrollRunIssue Issue(string code, string message, bool approved = false,
        bool overridden = false) => new()
    {
        Id = Guid.CreateVersion7(), Code = code, Message = message, MessageEn = message,
        IsApproved = approved, IsOverridden = overridden
    };

    [Fact]
    public void Issues_are_grouped_into_one_tab_per_type_with_arabic_labels()
    {
        var issues = new List<PayrollRunIssue>
        {
            Issue("INCOME_TAX", "ضريبة الدخل على الموظف"),
            Issue("LATE_DEDUCTION", "خصم تأخير 45 دقيقة"),
            Issue("INCOME_TAX", "ضريبة إضافية")
        };

        var groups = PayrollIssueGroups.Group(issues);

        Assert.Equal(2, groups.Count);
        Assert.Equal(3, groups.Sum(g => g.Total));
        var tax = Assert.Single(groups, g => g.Code == "INCOME_TAX");
        Assert.Equal("ضريبة", tax.Label);
        Assert.Equal(2, tax.Total);
        var late = Assert.Single(groups, g => g.Code == "LATE_DEDUCTION");
        Assert.Equal("خصم تأخير", late.Label);
        Assert.Equal(1, late.Total);
    }

    [Fact]
    public void Unknown_code_label_is_very_short_not_the_full_message()
    {
        var issues = new List<PayrollRunIssue>
        {
            Issue("SOMETHING_NEW", "ملاحظة جديدة بلا تعريب وتفاصيل كثيرة بعدها"),
            Issue("VAL_EXECUTED_QUANTITY_CATEGORY_OVER_LIMIT",
                "ريم: تنفيذ واحد كميته 2 أكبر من الرقم المحدد 1")
        };

        var groups = PayrollIssueGroups.Group(issues);

        Assert.Equal("ملاحظة جديدة بلا",
            groups.Single(g => g.Code == "SOMETHING_NEW").Label);
        Assert.Equal("كمية تنفيذ زائدة",
            groups.Single(g => g.Code.StartsWith("VAL_")).Label);
    }

    [Fact]
    public void Approval_or_override_closes_the_issue_and_counts_follow()
    {
        var issues = new List<PayrollRunIssue>
        {
            Issue("INCOME_TAX", "أ", approved: true),
            Issue("INCOME_TAX", "ب", overridden: true),
            Issue("INCOME_TAX", "ج")
        };

        var group = Assert.Single(PayrollIssueGroups.Group(issues));

        Assert.Equal(3, group.Total);
        Assert.Equal(1, group.Open);
        Assert.Equal(2, group.Closed);
        Assert.True(issues[0].IsClosed);
        Assert.True(issues[1].IsClosed);
        Assert.False(issues[2].IsClosed);
        // إلغاء الموافقة يعيدها مفتوحة: الحالة مشتقة لا مخزّنة.
        issues[0].IsApproved = false;
        Assert.False(issues[0].IsClosed);
    }

    [Fact]
    public async Task Comment_and_approval_are_saved_and_close_the_issue()
    {
        var repo = new PayrollRunRepository(_db.Factory);
        var runId = Guid.CreateVersion7();
        await using (var connection = await _db.Factory.OpenAsync())
        {
            await connection.ExecuteAsync("""
                INSERT INTO payroll_runs (id, status, salary_from, salary_to, variables_from,
                    variables_to, expected_payment_date)
                VALUES (@runId, 'calculated', @from, @to, @from, @to, @to)
                """, new { runId, from = new DateTime(2026, 12, 1), to = new DateTime(2026, 12, 31) });
        }
        var issueId = Guid.CreateVersion7();
        await repo.AddIssueAsync(new PayrollRunIssue
        {
            Id = issueId, PayrollRunId = runId, Severity = PayrollIssueSeverities.Warning,
            Code = "INCOME_TAX", Message = "ضريبة الدخل"
        });

        Assert.True(await repo.SetIssueCommentAsync(issueId, "  راجعتها مع المحاسب  "));
        var actor = await _db.AdminActorAsync();
        Assert.True(await repo.SetIssueApprovedAsync(issueId, true, actor.UserId));

        var issue = Assert.Single(await repo.ListIssuesAsync(runId));
        Assert.Equal("راجعتها مع المحاسب", issue.Comment);
        Assert.True(issue.IsApproved);
        Assert.True(issue.IsClosed);
        Assert.Equal(0, PayrollIssueGroups.Group(new[] { issue })[0].Open);
    }

    [Fact]
    public async Task Employee_review_is_stored_inside_the_same_run_only()
    {
        var repo = new PayrollRunRepository(_db.Factory);
        var runId = Guid.CreateVersion7();
        var otherRunId = Guid.CreateVersion7();
        var employeeId = Guid.CreateVersion7();
        await using (var connection = await _db.Factory.OpenAsync())
        {
            foreach (var id in new[] { runId, otherRunId })
                await connection.ExecuteAsync("""
                    INSERT INTO payroll_runs (id, status, salary_from, salary_to,
                        variables_from, variables_to, expected_payment_date)
                    VALUES (@id, 'calculated', @from, @to, @from, @to, @to)
                    """, new { id, from = new DateTime(2026, 12, 1), to = new DateTime(2026, 12, 31) });
            await connection.ExecuteAsync("""
                INSERT INTO employees (id, code, name_ar) VALUES (@employeeId, 'REV1', 'موظف مراجعة')
                """, new { employeeId });
        }
        await repo.UpsertRunEmployeeAsync(runId, employeeId, 1, "skipped", null, null, null, "X");
        var row = Assert.Single(await repo.ListRunEmployeesAsync(runId));
        var actor = await _db.AdminActorAsync();

        Assert.True(await repo.SetRunEmployeeReviewAsync(runId, row.Id,
            "  راجعت حالته  ", true, true, actor.UserId));
        // نفس السجل من دورة أخرى مرفوض: التسجيل داخل نفس الدورة فقط.
        Assert.False(await repo.SetRunEmployeeReviewAsync(otherRunId, row.Id,
            "لا", false, false, actor.UserId));
        // إعادة الحساب لا تمسح المراجعة.
        await repo.UpsertRunEmployeeAsync(runId, employeeId, 1, "calculated", null, null, null, null);

        var saved = Assert.Single(await repo.ListRunEmployeesAsync(runId));
        Assert.Equal("راجعت حالته", saved.ReviewComment);
        Assert.True(saved.IsApproved);
        Assert.True(saved.IsOverridden);
    }
}
