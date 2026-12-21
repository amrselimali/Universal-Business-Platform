using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// سداد المصروفات الآجلة (0340): جزئي ثم مكمل، فوق المستحق مرفوض، حارس
/// الخزينة، المسدد يخرج من القائمة، وتعريف الزر إخفاء واسم وخلية افتراضية.
/// </summary>
public sealed class DeferredExpensePaymentTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public DeferredExpensePaymentTests(TestDb db) => _db = db;

    private async Task<ActorContext> NormalUserAsync(Guid branch,
        params string[] actions)
    {
        var userId = await _db.CreateUserAsync(
            $"deferred-user-{Guid.NewGuid():N}"[..24], "Test-User!2026",
            new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleCode = $"DEFERRED-{Guid.NewGuid():N}"[..20];
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@roleCode, @roleCode) " +
            "RETURNING id", new { roleCode });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in actions.Length > 0
                     ? actions : new[] { ActionCodes.View, ActionCodes.Create })
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new { roleId, screen = ScreenCodes.OperatingExpenses, action });
        PermissionService.InvalidateAll();
        return new ActorContext
        {
            UserId = userId, Username = "deferred-user", Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Partial_then_completing_payment_and_definition_apply()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("DP-B-1", "فرع سداد آجل");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "DP-S-1", NameAr = "مورد آجل" });
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "DP-T-1", chart["1101"].Id);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 1000);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierPayable, chart["2100"].Id);

        async Task<OperatingExpense> DeferredAsync(decimal amount, string description,
            decimal quantity = 1, string? notes = null)
        {
            var draft = await _db.OperatingExpenses().CreateAsync(actor,
                new OperatingExpenseInput
                {
                    BranchId = branch, DocDate = DateTime.Today,
                    SupplierId = supplier.Id, Notes = notes,
                    Lines =
                    {
                        new OperatingExpenseLineInput
                        {
                            Description = description, Quantity = quantity,
                            UnitPrice = amount / quantity
                        }
                    }
                });
            return await _db.OperatingExpenses().PostAsync(actor, draft.Id);
        }

        var expense = await DeferredAsync(500, "فاتورة آجلة أولى", 4,
            "استلام جزئي بمحضر");
        var item = await _db.CreateItemAsync("DP-IT-1", "صنف آجل للبحث");
        var warehouse = await _db.CreateWarehouseAsync("DP-W-1",
            "مخزن سداد آجل", branch);
        await using (var connection = await _db.Factory.OpenAsync())
            await connection.ExecuteAsync(
                "UPDATE operating_expense_lines SET item_id = @itemId, " +
                "unit_id = @unitId, warehouse_id = @warehouseId " +
                "WHERE expense_id = @expenseId",
                new { itemId = item.Id, unitId = item.BaseUnitId,
                      warehouseId = warehouse, expenseId = expense.Id });
        var listed = await _db.OperatingExpenses().ListDeferredAsync(actor,
            "صنف آجل للبحث");
        var option = Assert.Single(listed, x => x.Id == expense.Id);
        Assert.Equal(500m, option.TotalAmount);
        Assert.Equal(0m, option.PaidAmount);
        Assert.Equal(500m, option.DueAmount);
        // بيانات سطر الاختيار: الكمية وملاحظات الاستلام وتاريخه.
        Assert.Equal("صنف آجل للبحث", option.ItemName);
        Assert.Equal(4m, option.Quantity);
        Assert.Equal("استلام جزئي بمحضر", option.ReceiptNotes);
        Assert.Equal(DateTime.Today, option.DocDate.Date);

        // سداد جزئي.
        var first = await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = expense.Id, TreasuryId = treasuryId, Amount = 200,
                DocDate = DateTime.Today, Notes = "دفعة أولى"
            });
        Assert.Equal(200m, first.Amount);
        Assert.NotNull(first.VoucherNo);
        var detail = await _db.OperatingExpenses().GetDeferredAsync(actor, expense.Id);
        Assert.Equal(200m, detail.PaidAmount);
        Assert.Equal(300m, detail.DueAmount);
        Assert.Single(detail.Payments);
        Assert.Equal(treasuryId, detail.Payments[0].TreasuryId);

        // قيد السداد: مدين ذمم الموردين / دائن الخزينة.
        await using (var connection = await _db.Factory.OpenAsync())
        {
            var lines = (await connection.QueryAsync<(Guid AccountId, decimal Debit,
                decimal Credit)>("""
                SELECT account_id AS AccountId, debit AS Debit, credit AS Credit
                FROM journal_entry_lines WHERE entry_id = @entryId ORDER BY line_no
                """, new { entryId = first.JournalEntryId })).ToList();
            Assert.Equal(chart["2100"].Id, lines[0].AccountId);
            Assert.Equal(200m, lines[0].Debit);
            Assert.Equal(chart["1101"].Id, lines[1].AccountId);
            Assert.Equal(200m, lines[1].Credit);
        }

        // فوق المستحق مرفوض.
        var exceeds = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().PayDeferredAsync(actor,
                new OperatingExpensePaymentInput
                {
                    ExpenseId = expense.Id, TreasuryId = treasuryId, Amount = 301,
                    DocDate = DateTime.Today
                }));
        Assert.Equal("validation.deferred_payment_exceeds_due", exceeds.Code);

        // سداد مكمل: يخرج من غير المسددة ويظهر مسدداً في الجدول.
        await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = expense.Id, TreasuryId = treasuryId, Amount = 300,
                DocDate = DateTime.Today
            });
        detail = await _db.OperatingExpenses().GetDeferredAsync(actor, expense.Id);
        Assert.Equal(500m, detail.PaidAmount);
        Assert.Equal(0m, detail.DueAmount);
        Assert.Equal(2, detail.Payments.Count);
        Assert.DoesNotContain(
            await _db.OperatingExpenses().ListDeferredAsync(actor, null),
            x => x.Id == expense.Id);
        var row = await _db.OperatingExpenses().GetAsync(actor, expense.Id);
        Assert.Equal(500m, row.PaidAmount);
        Assert.Equal(0m, row.DueAmount);
        var settled = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().PayDeferredAsync(actor,
                new OperatingExpensePaymentInput
                {
                    ExpenseId = expense.Id, TreasuryId = treasuryId, Amount = 1,
                    DocDate = DateTime.Today
                }));
        Assert.Equal("validation.deferred_payment_settled", settled.Code);

        // حارس الخزينة: المتاح 500 بعد السدادين، سداد 2000 مرفوض.
        var big = await DeferredAsync(5000, "فاتورة آجلة كبيرة");
        var guard = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().PayDeferredAsync(actor,
                new OperatingExpensePaymentInput
                {
                    ExpenseId = big.Id, TreasuryId = treasuryId, Amount = 2000,
                    DocDate = DateTime.Today
                }));
        Assert.Equal("validation.expense_treasury_balance", guard.Code);

        // خلايا سطر الاختيار وسطر السداد كلها في تعريف الزر بالإعدادات.
        Assert.Equal(
            new[] { "expense", "branch", "receipt_date", "item", "quantity", "due",
                    "receipt_notes",
                    "amount", "treasury", "notes", "register" },
            BuiltinExpenseButtons.Cells(BuiltinExpenseButtons.DeferredPayment)
                .Select(c => c.Key).ToArray());
        // الترتيب الافتراضي الحالي، ورقم ترتيب محفوظ في التعريف.
        var defaults = await _db.BuiltinButtons().ListAsync(actor);
        Assert.Equal(new[] { 10, 20, 30, 40, 50, 60 },
            defaults.Select(d => d.SortOrder).ToArray());

        // تعريف الزر: اسم مخصص ومبلغ غير معلّم بافتراضي 100 واسم عرض.
        var definitions = await _db.BuiltinButtons().ListAsync(actor);
        Assert.Equal(6, definitions.Count);
        Assert.True(definitions.Single(d =>
            d.ButtonKey == BuiltinExpenseButtons.DeferredPayment).ShowInScreen);
        await _db.BuiltinButtons().SaveAsync(actor, new BuiltinButtonDefinition
        {
            ButtonKey = BuiltinExpenseButtons.DeferredPayment,
            ShowInScreen = true,
            CustomName = "سداد موردين", SortOrder = 5,
            Cells =
            {
                new BuiltinButtonCell
                {
                    ButtonKey = BuiltinExpenseButtons.DeferredPayment,
                    CellKey = "amount", Show = false, DefaultValue = "100",
                    Label = "دفعة السداد"
                },
                new BuiltinButtonCell
                {
                    ButtonKey = BuiltinExpenseButtons.DeferredPayment,
                    CellKey = "receipt_notes", Show = false,
                    DefaultValue = "بلا ملاحظات", Label = "ملاحظة المحضر"
                },
                new BuiltinButtonCell
                {
                    ButtonKey = BuiltinExpenseButtons.DeferredPayment,
                    CellKey = "register", Show = true, Label = "سدّد الآن"
                }
            }
        });
        var normal = await NormalUserAsync(branch);
        var forNormal = (await _db.BuiltinButtons().ListAsync(normal))
            .Single(d => d.ButtonKey == BuiltinExpenseButtons.DeferredPayment);
        Assert.Equal("سداد موردين", forNormal.CustomName);
        Assert.False(forNormal.Cell("amount").Visible);
        Assert.Null(forNormal.Cell("amount").DefaultValue);
        Assert.False(forNormal.Cell("receipt_notes").Visible);
        Assert.Null(forNormal.Cell("receipt_notes").DefaultValue);
        Assert.Null(forNormal.Cell("receipt_notes").Label);
        Assert.Equal("سدّد الآن", forNormal.Cell("register").Label);
        Assert.Equal(5, forNormal.SortOrder);

        // طلب مباشر بمبلغ آخر يعمل بالافتراضي 100.
        var forced = await _db.OperatingExpenses().PayDeferredAsync(normal,
            new OperatingExpensePaymentInput
            {
                ExpenseId = big.Id, TreasuryId = treasuryId, Amount = 999,
                DocDate = DateTime.Today
            });
        Assert.Equal(100m, forced.Amount);

        // خلية اختيار غير معلّمة بافتراضي مصروف: السيرفر يفرضه ولو وصل
        // الطلب بلا اختيار، والمبلغ الافتراضي 100 يبقى.
        await _db.BuiltinButtons().SaveAsync(actor, new BuiltinButtonDefinition
        {
            ButtonKey = BuiltinExpenseButtons.DeferredPayment, ShowInScreen = true,
            SortOrder = 5,
            Cells =
            {
                new BuiltinButtonCell
                {
                    ButtonKey = BuiltinExpenseButtons.DeferredPayment,
                    CellKey = "expense", Show = false,
                    DefaultValue = big.Id.ToString()
                },
                new BuiltinButtonCell
                {
                    ButtonKey = BuiltinExpenseButtons.DeferredPayment,
                    CellKey = "amount", Show = false, DefaultValue = "100"
                }
            }
        });
        var byDefault = await _db.OperatingExpenses().PayDeferredAsync(normal,
            new OperatingExpensePaymentInput
            {
                ExpenseId = Guid.Empty, TreasuryId = treasuryId, Amount = 999,
                DocDate = DateTime.Today
            });
        Assert.Equal(big.Id, byDefault.ExpenseId);
        Assert.Equal(100m, byDefault.Amount);

        // إطفاء الزر يرفض السداد بطلب مباشر بلا صلاحية إعدادات.
        await _db.BuiltinButtons().SaveAsync(actor, new BuiltinButtonDefinition
        {
            ButtonKey = BuiltinExpenseButtons.DeferredPayment, ShowInScreen = false
        });
        var hidden = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().PayDeferredAsync(normal,
                new OperatingExpensePaymentInput
                {
                    ExpenseId = big.Id, TreasuryId = treasuryId, Amount = 50,
                    DocDate = DateTime.Today
                }));
        Assert.Equal("validation.expense_button_hidden", hidden.Code);
    }

    [Fact]
    public async Task Screen_load_path_works_with_screen_permission_only()
    {
        var admin = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("DP-B-3", "فرع تحميل الشاشة");
        // مستخدم بصلاحية عرض الشاشة فقط: لا إعدادات ولا افتراضيات.
        var viewer = await NormalUserAsync(branch, ActionCodes.View);
        Assert.Equal(6, (await _db.BuiltinButtons().ListAsync(viewer)).Count);
        Assert.NotNull(await _db.ExpenseButtons().ListActiveAsync(viewer));
        Assert.NotNull(await _db.OperatingExpenses().ListAsync(
            viewer, branch, null, null, null, null));
        Assert.NotNull(await _db.PurchaseReturns().ListAsync(
            viewer, branch, null, null));
        Assert.NotNull(await _db.OperatingExpenses().ListDeferredAsync(viewer, null));
        Assert.Single(await _db.BranchService().OptionsAsync(viewer));
        // وبلا صلاحية الشاشة يرفض التحميل رفضاً واضحاً لا انهياراً.
        var outsider = await NormalUserAsync(branch, ActionCodes.Print);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.BuiltinButtons().ListAsync(outsider));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.OperatingExpenses().ListAsync(outsider, branch, null, null, null, null));
        _ = admin;
    }

    [Fact]
    public async Task Payment_in_open_shift_hits_report_guard_and_cash_check_once()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("DP-B-2", "فرع شفت سداد");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "DP-S-2", NameAr = "مورد شفت سابق" });
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "DP-T-2", chart["1101"].Id);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 1000);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierPayable, chart["2100"].Id);

        // مصروف آجل من قبل الشفت: لا يظهر كمصروف جديد في شفت السداد.
        var draft = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        Description = "آجل شفت سابق", Quantity = 1, UnitPrice = 500
                    }
                }
            });
        var expense = await _db.OperatingExpenses().PostAsync(actor, draft.Id);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        async Task<decimal> AvailableAsync() =>
            (await _db.TreasuryService().CheckCashAvailabilityAsync(actor))
            .Single(b => b.BranchId == branch).Treasuries
            .Single(t => t.TreasuryId == treasuryId).Available;

        Assert.Equal(1000m, await AvailableAsync());
        var payment = await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = expense.Id, TreasuryId = treasuryId, Amount = 200,
                DocDate = DateTime.Today
            });
        Assert.Equal(shift.Id, payment.ShiftId);
        // النقد المتاح في الحارس وفحص النقدية نقص بقيمة السداد مرة واحدة.
        Assert.Equal(800m, await AvailableAsync());

        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        var row = Assert.Single(report.Expenses);
        Assert.Equal(200m, row.Amount);
        Assert.Contains("سداد مصروف آجل", row.Description);
        Assert.Equal(200m, report.ExpensesTotal);
        var count = report.CashCounts.Single(c => c.TreasuryId == treasuryId);
        Assert.Equal(800m, count.ExpectedCash);
    }
}
