using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// أزرار مصروفات مخصصة من الإعدادات (0334): تعريف زر بحسابه وخلاياه،
/// وحفظ مصروف منه بحساب الزر، وخلية غير معرفة لا تُقرأ، وغير النشط لا يظهر.
/// </summary>
public sealed class ExpenseButtonTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public ExpenseButtonTests(TestDb db) => _db = db;

    private async Task<ActorContext> UserWithAsync(string suffix, Guid branch,
        params string[] actions)
    {
        var userId = await _db.CreateUserAsync("btn-user-" + suffix, "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "BTN-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in actions)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new
            {
                roleId, screen = ScreenCodes.OperatingExpenses, action
            });
        PermissionService.InvalidateAll();
        return new ActorContext
        {
            UserId = userId, Username = "btn-user-" + suffix, Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Custom_button_saves_expense_with_its_account_and_cells_only()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-1", "فرع أزرار 1");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "BTN-S-1", NameAr = "مورد أزرار 1" });

        // زر بخلايا: بيان ومبلغ فقط، مورد افتراضي وآجل افتراضياً.
        var button = await _db.ExpenseButtons().SaveAsync(actor, new ExpenseButtonDefinition
        {
            Name = "مصروف الفرع",
            AccountId = chart["5300"].Id,
            SortOrder = 1,
            ShowDate = false,
            ShowDescription = true,
            ShowAmount = true,
            ShowTreasury = false,
            ShowSupplier = false,
            DefaultSupplierId = supplier.Id,
            DefaultOnCredit = true,
            DefaultDescription = "مصروف فرع"
        });
        Assert.Equal("5300", button.AccountCode);

        var active = await _db.ExpenseButtons().ListActiveAsync(actor);
        Assert.Contains(active, b => b.Id == button.Id);

        // المدير الأعلى صاحب صلاحية الافتراضيات: خلايا المورد والموظف غير
        // المعلّمة ظاهرة له بقيمها الافتراضية، وبلا تغيير تتطبق كما هي.
        var expense = await _db.ExpenseButtons().CreateExpenseAsync(actor, button.Id,
            new CustomExpenseInput { BranchId = branch, Amount = 250 });
        Assert.Equal(250m, expense.TotalAmount);
        Assert.Equal(supplier.Id, expense.SupplierId);
        Assert.Null(expense.TreasuryId);
        Assert.Null(expense.EmployeeId);
        Assert.Equal(button.Id, expense.CustomButtonId);
        Assert.Equal("مصروف الفرع", expense.CustomButtonName);
        var line = Assert.Single(expense.Lines);
        Assert.Equal(chart["5300"].Id, line.AccountId);
        Assert.Equal("مصروف فرع", line.Description);
    }

    [Fact]
    public async Task Inactive_button_is_hidden_and_rejected_and_definition_is_validated()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-2", "فرع أزرار 2");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "BTN-S-3", NameAr = "مورد أزرار 2" });

        // بلا خلية مورد وبلا مورد افتراضي: تعريف مرفوض.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ExpenseButtons().SaveAsync(actor, new ExpenseButtonDefinition
            {
                Name = "زر ناقص", AccountId = chart["5300"].Id, ShowSupplier = false
            }));

        var button = await _db.ExpenseButtons().SaveAsync(actor, new ExpenseButtonDefinition
        {
            Name = "زر مطفي",
            AccountId = chart["5300"].Id,
            IsActive = false,
            DefaultSupplierId = supplier.Id,
            DefaultOnCredit = true
        });
        var active = await _db.ExpenseButtons().ListActiveAsync(actor);
        Assert.DoesNotContain(active, b => b.Id == button.Id);
        var all = await _db.ExpenseButtons().ListAllAsync(actor);
        Assert.Contains(all, b => b.Id == button.Id && !b.IsActive);

        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ExpenseButtons().CreateExpenseAsync(actor, button.Id,
                new CustomExpenseInput { BranchId = branch, Amount = 10 }));
    }

    [Fact]
    public async Task Unchecked_defaults_hidden_without_permission_and_editable_with_it()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-3", "فرع أزرار 3");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-4", NameAr = "مورد أزرار 3" });
        var otherSupplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-5", NameAr = "مورد آخر 3" });

        // البيان فقط معلّم؛ المبلغ والمورد والخزينة/الآجل افتراضيات غير معلّمة.
        var button = await _db.ExpenseButtons().SaveAsync(admin,
            new ExpenseButtonDefinition
            {
                Name = "زر افتراضيات",
                AccountId = chart["5300"].Id,
                ShowDate = false,
                ShowDescription = true,
                ShowAmount = false,
                ShowTreasury = false,
                ShowSupplier = false,
                DefaultSupplierId = supplier.Id,
                DefaultOnCredit = true,
                DefaultAmount = 300,
                DefaultDescription = "بيان افتراضي"
            });

        var normal = await UserWithAsync("normal", branch,
            ActionCodes.View, ActionCodes.Create);
        var normalButtons = await _db.ExpenseButtons().ListActiveAsync(normal);
        var seenByNormal = Assert.Single(normalButtons, b => b.Id == button.Id);
        Assert.False(seenByNormal.CanShowDefaults);
        Assert.Null(seenByNormal.DefaultAmount);
        Assert.Null(seenByNormal.DefaultSupplierId);
        Assert.False(seenByNormal.DefaultOnCredit);

        // طلب مباشر بتغيير افتراضيات بلا صلاحية: تتطبق قيم التعريف.
        var expense = await _db.ExpenseButtons().CreateExpenseAsync(normal, button.Id,
            new CustomExpenseInput
            {
                BranchId = branch, Description = "تسجيل عادي",
                Amount = 999, SupplierId = otherSupplier.Id,
                OnCredit = false, TreasuryId = Guid.CreateVersion7()
            });
        Assert.Equal(300m, expense.TotalAmount);
        Assert.Equal(DateTime.Today, expense.DocDate.Date);
        // فرع غير مصرّح به للمستخدم يرفضه السيرفر.
        var otherBranch = await _db.CreateBranchAsync("BTN-B-4", "فرع آخر 3");
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.ExpenseButtons().CreateExpenseAsync(normal, button.Id,
                new CustomExpenseInput { BranchId = otherBranch }));
        Assert.Equal(supplier.Id, expense.SupplierId);
        Assert.Null(expense.TreasuryId);

        var holder = await UserWithAsync("holder", branch,
            ActionCodes.View, ActionCodes.Create,
            ActionCodes.ShowExpenseButtonDefaults);
        var holderButtons = await _db.ExpenseButtons().ListActiveAsync(holder);
        var seenByHolder = Assert.Single(holderButtons, b => b.Id == button.Id);
        Assert.True(seenByHolder.CanShowDefaults);
        Assert.Equal(300m, seenByHolder.DefaultAmount);
        Assert.Equal(supplier.Id, seenByHolder.DefaultSupplierId);
        Assert.True(seenByHolder.DefaultOnCredit);

        // صاحب الصلاحية يغيّر الافتراضيات لهذا التسجيل فقط.
        var changed = await _db.ExpenseButtons().CreateExpenseAsync(holder, button.Id,
            new CustomExpenseInput
            {
                BranchId = branch, Description = "تسجيل صاحب صلاحية",
                Amount = 450, SupplierId = otherSupplier.Id, OnCredit = true
            });
        Assert.Equal(450m, changed.TotalAmount);
        Assert.Equal(otherSupplier.Id, changed.SupplierId);
        var definition = Assert.Single(
            await _db.ExpenseButtons().ListAllAsync(admin), b => b.Id == button.Id);
        Assert.Equal(300m, definition.DefaultAmount);
        Assert.Equal(supplier.Id, definition.DefaultSupplierId);
    }
    [Fact]
    public async Task Cell_display_labels_saved_and_blank_stays_original()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-5", "فرع أسماء عرض");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-6", NameAr = "مورد أسماء عرض" });

        // الكمية معلّمة باسم عرض، والمبلغ غير معلّم باسم عرض وافتراضي،
        // وباقي الخلايا بلا اسم عرض فتبقى بأسمائها الأصلية.
        var button = await _db.ExpenseButtons().SaveAsync(admin,
            new ExpenseButtonDefinition
            {
                Name = "زر أسماء عرض",
                AccountId = chart["5300"].Id,
                ShowQuantity = true,
                LabelQuantity = "عدد الجلسات",
                ShowAmount = false,
                LabelAmount = "قيمة الجلسات",
                DefaultAmount = 200,
                ShowSupplier = false,
                DefaultSupplierId = supplier.Id,
                DefaultOnCredit = true,
                LabelDescription = "   "
            });
        Assert.Equal("عدد الجلسات", button.LabelQuantity);
        Assert.Equal("قيمة الجلسات", button.LabelAmount);
        Assert.Null(button.LabelDescription);
        Assert.Null(button.LabelNotes);

        // صاحب صلاحية الافتراضيات يرى اسم عرض الخلية غير المعلّمة،
        // ومن بلا الصلاحية لا يصله اسمها ولا قيمتها.
        var holder = await UserWithAsync("labels-holder", branch,
            ActionCodes.View, ActionCodes.Create,
            ActionCodes.ShowExpenseButtonDefaults);
        var seenByHolder = Assert.Single(
            await _db.ExpenseButtons().ListActiveAsync(holder), b => b.Id == button.Id);
        Assert.Equal("عدد الجلسات", seenByHolder.LabelQuantity);
        Assert.Equal("قيمة الجلسات", seenByHolder.LabelAmount);

        var normal = await UserWithAsync("labels-normal", branch,
            ActionCodes.View, ActionCodes.Create);
        var seenByNormal = Assert.Single(
            await _db.ExpenseButtons().ListActiveAsync(normal), b => b.Id == button.Id);
        Assert.Equal("عدد الجلسات", seenByNormal.LabelQuantity);
        Assert.Null(seenByNormal.LabelAmount);
        Assert.Null(seenByNormal.DefaultAmount);

        // تعديل اسم العرض وإفراغه يعيد الاسم الأصلي.
        button.LabelQuantity = null;
        var updated = await _db.ExpenseButtons().SaveAsync(admin, button);
        Assert.Null(updated.LabelQuantity);
        Assert.Equal("قيمة الجلسات", updated.LabelAmount);
    }
    [Fact]
    public async Task New_button_date_and_treasury_unchecked_and_draft_edit_keeps_account_and_notes()
    {
        // زر جديد: التاريخ وطريقة السداد غير معلّمتين افتراضياً.
        var fresh = new ExpenseButtonDefinition();
        Assert.False(fresh.ShowDate);
        Assert.False(fresh.ShowTreasury);

        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-6", "فرع تعديل مسودة");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-7", NameAr = "مورد تعديل مسودة" });
        var employeeId = Guid.CreateVersion7();
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "INSERT INTO employees (id, code, name_ar) VALUES (@employeeId, 'BTN-E-1', 'موظف زر')",
                new { employeeId });

        var button = await _db.ExpenseButtons().SaveAsync(admin,
            new ExpenseButtonDefinition
            {
                Name = "حساب دكتور دروب",
                AccountId = chart["5300"].Id,
                ShowAmount = true,
                ShowEmployee = true,
                ShowNotes = true,
                DefaultSupplierId = supplier.Id,
                DefaultOnCredit = true
            });
        Assert.False(button.ShowDate);
        Assert.False(button.ShowTreasury);

        var draft = await _db.ExpenseButtons().CreateExpenseAsync(admin, button.Id,
            new CustomExpenseInput
            {
                BranchId = branch, Amount = 400, EmployeeId = employeeId,
                Notes = "ملاحظة الزر الأصلية"
            });
        Assert.Equal(DateTime.Today, draft.DocDate.Date);
        Assert.Null(draft.TreasuryId);

        // تعديل من حوار إضافة مصروف: لا حساب سطر ولا ملاحظات في الطلب.
        var edited = await _db.OperatingExpenses().UpdateAsync(admin, draft.Id,
            new OperatingExpenseInput
            {
                BranchId = branch,
                DocDate = draft.DocDate,
                SupplierId = supplier.Id,
                TreasuryId = null,
                Lines = new List<OperatingExpenseLineInput>
                {
                    new() { Description = "بيان معدّل", Quantity = 1, UnitPrice = 450 }
                }
            });
        Assert.Equal(450m, edited.TotalAmount);
        Assert.Equal("ملاحظة الزر الأصلية", edited.Notes);
        Assert.Equal(button.Id, edited.CustomButtonId);
        Assert.Equal(employeeId, edited.EmployeeId);
        var line = Assert.Single(edited.Lines);
        Assert.Equal(chart["5300"].Id, line.AccountId);
    }
    [Fact]
    public async Task On_credit_cell_is_separate_from_treasury_cell_four_combinations()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-7", "فرع آجل مستقل");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-8", NameAr = "مورد آجل مستقل" });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "BTN-T-1", NameAr = "خزينة زر",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, admin.UserId);
        await _db.TreasuryRepo.CreateMethodAsync(Guid.CreateVersion7(),
            new TreasuryMethodInput
            { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, admin.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 100000);
        var normal = await UserWithAsync("credit-normal", branch,
            ActionCodes.View, ActionCodes.Create);

        async Task<ExpenseButtonDefinition> MakeButton(string name, bool showTreasury,
            bool showOnCredit, bool defaultOnCredit) =>
            await _db.ExpenseButtons().SaveAsync(admin, new ExpenseButtonDefinition
            {
                Name = name, AccountId = chart["5300"].Id, ShowAmount = true,
                ShowTreasury = showTreasury, ShowOnCredit = showOnCredit,
                LabelOnCredit = "آجل مخصص", LabelTreasury = "خزينة مخصصة",
                DefaultSupplierId = supplier.Id, DefaultOnCredit = defaultOnCredit,
                DefaultTreasuryId = treasuryId
            });

        // ١) الخزينة وآجل ظاهران: يختار آجل فلا تُطلب خزينة.
        var both = await MakeButton("زر الاثنين", true, true, false);
        var seenBoth = Assert.Single(
            await _db.ExpenseButtons().ListActiveAsync(normal), b => b.Id == both.Id);
        Assert.Equal("آجل مخصص", seenBoth.LabelOnCredit);
        Assert.Equal("خزينة مخصصة", seenBoth.LabelTreasury);
        var e1 = await _db.ExpenseButtons().CreateExpenseAsync(normal, both.Id,
            new CustomExpenseInput { BranchId = branch, Amount = 10, OnCredit = true });
        Assert.Null(e1.TreasuryId);

        // ٢) الخزينة ظاهرة وآجل مخفي وافتراضيه آجل: لا يظهر ولا يقدر يطفئه،
        //    ولا تُطلب خزينة رغم ظهور خليتها.
        var treasuryOnly = await MakeButton("زر خزينة فقط", true, false, true);
        var seenTreasury = Assert.Single(
            await _db.ExpenseButtons().ListActiveAsync(normal), b => b.Id == treasuryOnly.Id);
        Assert.Null(seenTreasury.LabelOnCredit);
        Assert.False(seenTreasury.DefaultOnCredit);
        Assert.Equal("خزينة مخصصة", seenTreasury.LabelTreasury);
        var e2 = await _db.ExpenseButtons().CreateExpenseAsync(normal, treasuryOnly.Id,
            new CustomExpenseInput
            { BranchId = branch, Amount = 20, OnCredit = false, TreasuryId = treasuryId });
        Assert.Null(e2.TreasuryId);

        // ٣) آجل ظاهر والخزينة مخفية: يطفئ آجل فتُطلب الخزينة الافتراضية.
        var creditOnly = await MakeButton("زر آجل فقط", false, true, true);
        var seenCredit = Assert.Single(
            await _db.ExpenseButtons().ListActiveAsync(normal), b => b.Id == creditOnly.Id);
        Assert.Equal("آجل مخصص", seenCredit.LabelOnCredit);
        Assert.Null(seenCredit.LabelTreasury);
        Assert.Null(seenCredit.DefaultTreasuryId);
        var e3 = await _db.ExpenseButtons().CreateExpenseAsync(normal, creditOnly.Id,
            new CustomExpenseInput { BranchId = branch, Amount = 30, OnCredit = false });
        Assert.Equal(treasuryId, e3.TreasuryId);

        // ٤) الاثنان مخفيان وافتراضي آجل مطفي: مدفوع من الخزينة الافتراضية،
        //    وطلب آجل مباشر لا يغيّر الافتراضي.
        var neither = await MakeButton("زر مخفي الاثنين", false, false, false);
        var seenNeither = Assert.Single(
            await _db.ExpenseButtons().ListActiveAsync(normal), b => b.Id == neither.Id);
        Assert.Null(seenNeither.LabelOnCredit);
        Assert.Null(seenNeither.LabelTreasury);
        var e4 = await _db.ExpenseButtons().CreateExpenseAsync(normal, neither.Id,
            new CustomExpenseInput { BranchId = branch, Amount = 40, OnCredit = true });
        Assert.Equal(treasuryId, e4.TreasuryId);
    }

    [Fact]
    public async Task Quantity_and_unit_price_button_value_is_quantity_times_unit_price()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-6", "فرع أزرار 6");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-6", NameAr = "مورد أزرار 6" });

        // زر استلام: كمية وسعر وحدة وقيمة معلّمة، فالقيمة معادلة لا إدخال.
        var button = await _db.ExpenseButtons().SaveAsync(actor,
            new ExpenseButtonDefinition
            {
                Name = "استلام مع السداد",
                AccountId = chart["5300"].Id,
                ShowQuantity = true,
                ShowUnitPrice = true,
                ShowAmount = true,
                DefaultSupplierId = supplier.Id,
                DefaultOnCredit = true
            });

        // قيمة مرسلة مخالفة لا تدخل: الخادم يعيد حساب 2 × 10 = 20.
        var expense = await _db.ExpenseButtons().CreateExpenseAsync(actor, button.Id,
            new CustomExpenseInput
            {
                BranchId = branch, Quantity = 2, UnitPrice = 10, Amount = 999
            });
        Assert.Equal(20m, expense.TotalAmount);
        var line = Assert.Single(expense.Lines);
        Assert.Equal(2m, line.Quantity);
        Assert.Equal(10m, line.UnitPrice);
    }
}
