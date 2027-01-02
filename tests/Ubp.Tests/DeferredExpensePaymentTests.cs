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

    /// <summary>
    /// إلغاء اشتراط الترحيل: الاستلام الآجل المسودة يظهر ويُسدد جزئياً
    /// وكلياً ويبقى مسودة بلا مخزون، ويُقفل عن التعديل والحذف بعد أول
    /// سداد، واعتماد شفت نافذته يرحّله مرة واحدة بلا سند صرف ثانٍ.
    /// </summary>
    [Fact]
    public async Task Draft_deferred_receipts_pay_without_posting()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("DP-B-4", "فرع استلام مسودة");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "DP-S-4", NameAr = "مورد نقدى" });
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "DP-T-4", chart["1101"].Id);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 30000);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierPayable, chart["2100"].Id);
        var item = await _db.CreateItemAsync("DP-IT-4", "فيلر");
        var warehouse = await _db.CreateWarehouseAsync("DP-W-4", "مخزن مسودة",
            branch);

        async Task<OperatingExpense> ReceiptAsync(decimal amount, decimal qty,
            bool withItem = false) =>
            await _db.OperatingExpenses().CreateAsync(actor,
                new OperatingExpenseInput
                {
                    BranchId = branch, DocDate = DateTime.Today,
                    SupplierId = supplier.Id,
                    Lines =
                    {
                        new OperatingExpenseLineInput
                        {
                            Description = "استلام بدون سداد", Quantity = qty,
                            UnitPrice = amount / qty,
                            ItemId = withItem ? item.Id : null,
                            UnitId = withItem ? item.BaseUnitId : null,
                            WarehouseId = withItem ? warehouse : null
                        }
                    }
                });

        // حالة المستر: ثلاثة استلامات مسودة آجلة تظهر كلها بمستحقها.
        var filler = await ReceiptAsync(4200, 1, withItem: true);
        var booster2 = await ReceiptAsync(5800, 2);
        var booster1 = await ReceiptAsync(4000, 1);
        var listed = await _db.OperatingExpenses().ListDeferredAsync(actor, null);
        foreach (var (doc, due) in new[] { (filler, 4200m), (booster2, 5800m),
                                           (booster1, 4000m) })
        {
            var option = Assert.Single(listed, x => x.Id == doc.Id);
            Assert.True(option.IsDraft);
            Assert.Equal(due, option.DueAmount);
        }

        // سداد جزئي بلا شفت مفتوح: المستند يبقى مسودة والمخزون لا يدخل.
        var partial = await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = filler.Id, TreasuryId = treasuryId, Amount = 2000,
                DocDate = DateTime.Today
            });
        Assert.Contains("مسودة", partial.Notes);
        var afterPartial = await _db.OperatingExpenses().GetAsync(actor, filler.Id);
        Assert.True(afterPartial.IsDraft);
        Assert.Equal(2000m, afterPartial.PaidAmount);
        Assert.Equal(2200m, afterPartial.DueAmount);
        await using (var connection = await _db.Factory.OpenAsync())
            Assert.Equal(0m, await connection.ExecuteScalarAsync<decimal>("""
                SELECT COALESCE((SELECT on_hand FROM stock_balances
                                 WHERE item_id = @item AND warehouse_id = @wh), 0)
                """, new { item = item.Id, wh = warehouse }));

        // فوق المتبقي مرفوض، والتعديل والحذف مقفولان بعد أول سداد.
        var exceeds = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().PayDeferredAsync(actor,
                new OperatingExpensePaymentInput
                {
                    ExpenseId = filler.Id, TreasuryId = treasuryId, Amount = 2201,
                    DocDate = DateTime.Today
                }));
        Assert.Equal("validation.deferred_payment_exceeds_due", exceeds.Code);
        var edit = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().UpdateAsync(actor, filler.Id,
                new OperatingExpenseInput
                {
                    BranchId = branch, DocDate = DateTime.Today,
                    SupplierId = supplier.Id, TreasuryId = treasuryId,
                    Lines =
                    {
                        new OperatingExpenseLineInput
                        { Description = "تعديل", Quantity = 1, UnitPrice = 4200 }
                    }
                }));
        Assert.Equal("validation.deferred_draft_paid_locked", edit.Code);
        var delete = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().DeleteAsync(actor, filler.Id));
        Assert.Equal("validation.deferred_draft_paid_locked", delete.Code);

        // إكمال الثلاثة: تخرج من القائمة وتبقى مسودة.
        foreach (var (doc, amount) in new[] { (filler, 2200m), (booster2, 5800m),
                                              (booster1, 4000m) })
            await _db.OperatingExpenses().PayDeferredAsync(actor,
                new OperatingExpensePaymentInput
                {
                    ExpenseId = doc.Id, TreasuryId = treasuryId, Amount = amount,
                    DocDate = DateTime.Today
                });
        listed = await _db.OperatingExpenses().ListDeferredAsync(actor, null);
        Assert.DoesNotContain(listed, x =>
            x.Id == filler.Id || x.Id == booster2.Id || x.Id == booster1.Id);
        Assert.True((await _db.OperatingExpenses().GetAsync(actor, booster2.Id))
            .IsDraft);

        // اعتماد شفت نافذة استلام مسدد جزئياً: يرحّله مرة واحدة بلا سند
        // صرف ثانٍ، وصافي ذمم المورد هو المتبقي.
        // عدّ إغلاق أول يرسّخ متاح الخزينة لشفت الاعتماد التالي.
        var firstShift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await _db.TreasuryService().CloseShiftAsync(actor, firstShift.Id,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = treasuryId, CountedCash = 16000 } });
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var inShift = await ReceiptAsync(1000, 1);
        await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = inShift.Id, TreasuryId = treasuryId, Amount = 400,
                DocDate = DateTime.Today
            });
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        var posted = await _db.OperatingExpenses().GetAsync(actor, inShift.Id);
        Assert.False(posted.IsDraft);
        Assert.Equal(600m, posted.DueAmount);
        await using (var connection = await _db.Factory.OpenAsync())
        {
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>("""
                SELECT count(*)::int FROM operating_expense_payments
                WHERE expense_id = @id
                """, new { id = inShift.Id }));
            Assert.Equal(600m, await connection.ExecuteScalarAsync<decimal>("""
                SELECT COALESCE(SUM(l.credit - l.debit), 0)
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id
                WHERE l.account_id = @payable AND l.supplier_id = @supplier
                  AND e.status = 'posted'
                  AND e.id IN (SELECT journal_entry_id FROM operating_expenses
                               WHERE id = @id
                               UNION SELECT journal_entry_id
                               FROM operating_expense_payments
                               WHERE expense_id = @id)
                """, new { payable = chart["2100"].Id, supplier = supplier.Id,
                           id = inShift.Id }));
        }
    }
}
