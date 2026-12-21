using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Web.Pages.Expenses;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0342: عمودا الحالة والإجراءات بصلاحيتين مستقلتين، فلتر القيمة
/// المستحقة، فلتر نوع من كل أزرار الصفحة، ومصروف نقدي مسودة مسدد
/// بقيمته ومستحقه صفر.
/// </summary>
public sealed class OperatingExpenseColumnsFilterTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public OperatingExpenseColumnsFilterTests(TestDb db) => _db = db;

    private static OperatingExpenses.DisplayRow Row(
        decimal total, Guid? treasuryId, string status, decimal paid = 0,
        Guid? customButtonId = null, string? description = null,
        string? notes = null) => new(new OperatingExpense
        {
            Id = Guid.NewGuid(), DocDate = DateTime.Today, SupplierName = "مورد",
            TotalAmount = total, TreasuryId = treasuryId, Status = status,
            PaidAmount = paid, CustomButtonId = customButtonId,
            Description = description, Notes = notes,
            CreatedAt = DateTimeOffset.UtcNow
        }, null);

    [Fact]
    public void Column_permissions_are_independent_and_grantable()
    {
        var actions = AppRegistry.ByCode[ScreenCodes.OperatingExpenses]
            .Actions.Select(a => a.Code).ToArray();
        Assert.Contains(ActionCodes.ShowExpenseStatusColumn, actions);
        Assert.Contains(ActionCodes.ShowExpenseActionsColumn, actions);
        Assert.NotEqual(ActionCodes.ShowExpenseStatusColumn,
            ActionCodes.ShowExpenseActionsColumn);
    }

    [Fact]
    public void Cash_and_intermediary_paid_in_full_draft_or_posted_only_deferred_due()
    {
        var treasury = Guid.NewGuid();
        // نقدي/وسيط (خزينة محددة): مسودة ومرحّل مسدد كاملاً ومستحق صفر،
        // ومنه مصروف الصورة 340 نقدي مسودة.
        foreach (var status in new[]
                 { OperatingExpenseStatuses.Draft, OperatingExpenseStatuses.Posted })
        {
            var cash = Row(340, treasury, status);
            Assert.Equal(340m, cash.PaidAmount);
            Assert.Equal(0m, cash.DueAmount);
        }
        // آجل مرحّل جزئي السداد: المستحق الباقي فقط.
        var deferred = Row(500, null, OperatingExpenseStatuses.Posted, paid: 200);
        Assert.Equal(200m, deferred.PaidAmount);
        Assert.Equal(300m, deferred.DueAmount);
        // آجل مسودة لم يُسدد منه شيء.
        var deferredDraft = Row(500, null, OperatingExpenseStatuses.Draft);
        Assert.Equal(0m, deferredDraft.PaidAmount);
        Assert.Equal(500m, deferredDraft.DueAmount);
    }

    [Fact]
    public void Due_range_and_type_filters_apply_together()
    {
        var treasury = Guid.NewGuid();
        var customId = Guid.NewGuid();
        var rows = new[]
        {
            Row(340, treasury, OperatingExpenseStatuses.Draft),
            Row(500, null, OperatingExpenseStatuses.Posted, paid: 200),
            Row(900, null, OperatingExpenseStatuses.Posted),
            Row(100, null, OperatingExpenseStatuses.Posted, paid: 100,
                customButtonId: customId)
        };
        // نطاق مستحق شامل الحدين.
        Assert.Equal(new[] { 300m },
            OperatingExpenses.FilterRows(rows, null, 300, 300)
                .Select(r => r.DueAmount).ToArray());
        Assert.Equal(2, OperatingExpenses.FilterRows(rows, null, 1, null).Count);
        Assert.Equal(2, OperatingExpenses.FilterRows(rows, null, null, 0).Count);
        // نوع سداد آجل: من سُدد منه شيء فقط.
        Assert.Equal(2, OperatingExpenses.FilterRows(
            rows, BuiltinExpenseButtons.DeferredPayment).Count);
        // زر مخصص جديد بنوعه.
        Assert.Single(OperatingExpenses.FilterRows(rows, $"custom:{customId}"));
        // أزرار بلا مستندات في الجدول: لا صفوف.
        Assert.Empty(OperatingExpenses.FilterRows(
            rows, BuiltinExpenseButtons.CashHandover));
        Assert.Empty(OperatingExpenses.FilterRows(
            rows, BuiltinExpenseButtons.EmployeeAdvance));
        Assert.Empty(OperatingExpenses.FilterRows(
            rows, BuiltinExpenseButtons.ItemTransfer));
    }

    [Fact]
    public void Notes_column_shows_description_then_notes_and_searches_both()
    {
        var both = Row(100, null, OperatingExpenseStatuses.Posted,
            description: "بيان الاستلام", notes: "ملاحظة المتابعة");
        var duplicate = Row(100, null, OperatingExpenseStatuses.Posted,
            description: "نفس النص", notes: "نفس النص");
        var notesOnly = Row(100, null, OperatingExpenseStatuses.Posted,
            notes: "ملاحظة فقط");
        Assert.Equal("بيان الاستلام — ملاحظة المتابعة", both.Notes);
        Assert.Equal("نفس النص", duplicate.Notes);
        Assert.Equal("ملاحظة فقط", notesOnly.Notes);
        var rows = new[] { both, duplicate, notesOnly };
        Assert.Single(OperatingExpenses.FilterRows(rows, null,
            notesSearch: "بيان الاستلام"));
        Assert.Single(OperatingExpenses.FilterRows(rows, null,
            notesSearch: "ملاحظة المتابعة"));
        Assert.Empty(OperatingExpenses.FilterRows(rows, null,
            notesSearch: "غير موجود"));
    }

    [Fact]
    public void Type_options_come_from_all_page_buttons_including_new_custom()
    {
        var custom = new ExpenseButtonDefinition
        {
            Id = Guid.NewGuid(), Name = "زر جديد", SortOrder = 15
        };
        var defs = BuiltinExpenseButtons.Keys.Select(key =>
            new BuiltinButtonDefinition
            {
                ButtonKey = key,
                ShowInScreen = key != BuiltinExpenseButtons.ItemTransfer,
                SortOrder = BuiltinExpenseButtons.DefaultSortOrder(key)
            }).ToList();
        var entries = OperatingExpenses.TypeOptionEntries(defs, new[] { custom });
        // كل زر ظاهر في الصفحة بترتيبه، والمخصص الجديد بينها بترتيبه،
        // والمطفي من الإعدادات غائب.
        Assert.Equal(new[]
            {
                BuiltinExpenseButtons.Expense, $"custom:{custom.Id}",
                BuiltinExpenseButtons.CashHandover,
                BuiltinExpenseButtons.EmployeeAdvance,
                BuiltinExpenseButtons.PurchaseReturn,
                BuiltinExpenseButtons.DeferredPayment
            },
            entries.Select(e => e.Key).ToArray());
        Assert.Equal("زر جديد", entries[1].Label);
    }

    [Fact]
    public void Branch_filter_defaults_to_all_authorized_and_drops_unauthorized()
    {
        var a = new Branch { Id = Guid.NewGuid() };
        var b = new Branch { Id = Guid.NewGuid() };
        var authorized = new[] { a, b };
        Assert.Equal(new[] { a.Id, b.Id },
            OperatingExpenses.DefaultFilterBranchIds(authorized).OrderBy(x =>
                x == a.Id ? 0 : 1).ToArray());
        // محدد فيه فرع غير مصرح: يسقط ولا يصل الخدمة.
        Assert.Equal(new[] { b.Id }, OperatingExpenses.SelectedFilterBranches(
            new[] { Guid.NewGuid(), b.Id }, authorized).ToArray());
        Assert.Empty(OperatingExpenses.SelectedFilterBranches(
            Array.Empty<Guid>(), authorized));
    }

    private async Task<ActorContext> UserAsync(Guid branch, params string[] actions)
    {
        var userId = await _db.CreateUserAsync(
            $"col-user-{Guid.NewGuid():N}"[..24], "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleCode = $"COL-{Guid.NewGuid():N}"[..20];
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@roleCode, @roleCode) " +
            "RETURNING id", new { roleCode });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in actions)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new { roleId, screen = ScreenCodes.OperatingExpenses, action });
        PermissionService.InvalidateAll();
        return new ActorContext
        {
            UserId = userId, Username = "col-user", Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Column_data_reaches_only_its_permission_holder()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("COL-B-1", "فرع أعمدة");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "COL-S-1", NameAr = "مورد أعمدة" });
        await _db.AccountingSettings().SetDefaultAsync(admin,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(admin,
            PostingKeys.SupplierPayable, chart["2100"].Id);
        var draft = await _db.OperatingExpenses().CreateAsync(admin,
            new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today,
                SupplierId = supplier.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    { Description = "آجل أعمدة", Quantity = 1, UnitPrice = 340 }
                }
            });
        var posted = await _db.OperatingExpenses().PostAsync(admin, draft.Id);
        Assert.NotNull(posted.JournalEntryId);

        async Task<OperatingExpense> ListedAsync(ActorContext actor) =>
            Assert.Single(await _db.OperatingExpenses().ListAsync(
                actor, branch, null, null, null, null), e => e.Id == posted.Id);

        // عرض فقط: لا حالة ولا رابط قيد يصلانه.
        var viewer = await UserAsync(branch, ActionCodes.View);
        var forViewer = await ListedAsync(viewer);
        Assert.Equal("", forViewer.Status);
        Assert.Null(forViewer.JournalEntryId);
        // صلاحية الحالة وحدها: الحالة تصل ورابط القيد لا.
        var statusOnly = await UserAsync(branch, ActionCodes.View,
            ActionCodes.ShowExpenseStatusColumn);
        var forStatus = await ListedAsync(statusOnly);
        Assert.Equal(OperatingExpenseStatuses.Posted, forStatus.Status);
        Assert.Null(forStatus.JournalEntryId);
        // صلاحية الإجراءات وحدها: رابط القيد يصل.
        var actionsOnly = await UserAsync(branch, ActionCodes.View,
            ActionCodes.ShowExpenseActionsColumn);
        Assert.NotNull((await ListedAsync(actionsOnly)).JournalEntryId);
        // المدير الأعلى يرى الكل بتجاوزه.
        var forAdmin = await ListedAsync(admin);
        Assert.Equal(OperatingExpenseStatuses.Posted, forAdmin.Status);
        Assert.NotNull(forAdmin.JournalEntryId);
        // المصروف النقدي/الآجل المرحّل هنا آجل: في قائمة غير المسددة،
        // ولو كان نقدياً لما دخلها (شرطها خزينة فارغة ومرحّل).
        Assert.Contains(await _db.OperatingExpenses().ListDeferredAsync(admin, null),
            o => o.Id == posted.Id && o.DueAmount == 340m);
        // قائمة الآجل على الفروع المختارة في الفلتر فقط واسم الفرع معها.
        var selected = await _db.OperatingExpenses().ListDeferredAsync(
            admin, null, selectedBranchIds: new[] { branch });
        Assert.Contains(selected,
            o => o.Id == posted.Id && o.BranchName == "فرع أعمدة");
        Assert.DoesNotContain(await _db.OperatingExpenses().ListDeferredAsync(
                admin, null, selectedBranchIds: new[] { Guid.NewGuid() }),
            o => o.Id == posted.Id);
        // فرع مختار غير مصرح للمستخدم العادي: قائمة فارغة لا كل الفروع.
        Assert.Empty(await _db.OperatingExpenses().ListDeferredAsync(
            viewer, null, selectedBranchIds: new[] { Guid.NewGuid() }));
    }
}
