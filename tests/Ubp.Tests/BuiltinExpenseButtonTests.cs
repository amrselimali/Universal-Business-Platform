using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// أزرار مصروفات تشغيلية الحالية بسطور تسجيل وتعريف في الإعدادات (0338):
/// إظهار واسم مخصص وخلايا بتعليم وافتراضي واسم عرض، وافتراضي التحديث
/// كما هو، والمطفي مرفوض بطلب مباشر بلا صلاحية إعدادات.
/// </summary>
public sealed class BuiltinExpenseButtonTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public BuiltinExpenseButtonTests(TestDb db) => _db = db;

    private async Task<ActorContext> NormalUserAsync(string suffix, Guid branch)
    {
        var userId = await _db.CreateUserAsync("builtin-user-" + suffix,
            "Test-User!2026", new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "BUILTIN-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var action in new[] { ActionCodes.View, ActionCodes.Create })
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new { roleId, screen = ScreenCodes.OperatingExpenses, action });
        PermissionService.InvalidateAll();
        return new ActorContext
        {
            UserId = userId, Username = "builtin-user-" + suffix, Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Inline_types_save_and_definition_defaults_and_visibility_apply()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BB-B-1", "فرع أزرار حالية");
        var otherBranch = await _db.CreateBranchAsync("BB-B-2", "فرع آخر");
        var warehouse = await _db.CreateWarehouseAsync("BB-W-1", "مخزن", branch);
        await _db.CreateWarehouseAsync("BB-W-2", "مخزن آخر", otherBranch);
        var item = await _db.CreateItemAsync("BB-IT-1", "صنف أزرار");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BB-S-1", NameAr = "مورد أزرار" });
        var employeeId = await _db.CreateEmployeeAsync("BB-E-1", "موظف أزرار", branch);
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "BB-T-1", chart["1101"].Id);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 100000);
        await _db.PostReceiptAsync(item, branch, warehouse, 20, 10);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.EmployeeAdvances, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashClearing, chart["1101"].Id);

        // الافتراضي عند التحديث: كل زر ظاهر وكل خلية معلّمة وبلا اسم مخصص.
        var defaults = await _db.BuiltinButtons().ListAsync(actor);
        Assert.Equal(5, defaults.Count);
        Assert.All(defaults, d =>
        {
            Assert.True(d.ShowInScreen);
            Assert.Null(d.CustomName);
            Assert.All(d.Cells, c => Assert.True(c.Show));
        });

        // حفظ الأنواع من سطورها (نفس خدمات الحوارات سابقاً).
        var expense = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
                TreasuryId = treasuryId,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        Description = "مصروف سطر", Quantity = 1, UnitPrice = 100
                    }
                }
            });
        Assert.Equal(100m, expense.TotalAmount);

        var handoverId = await _db.TreasuryService().CreateCashHandoverAsync(actor,
            new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 200,
                DocDate = DateTime.Today, Notes = "تسليم سطر"
            });
        Assert.NotEqual(Guid.Empty, handoverId);

        var advance = await _db.AdvanceService().CreateAsync(actor,
            new EmployeeAdvanceInput
            {
                BranchId = branch, EmployeeId = employeeId, TreasuryId = treasuryId,
                Amount = 300, DocDate = DateTime.Today, RequestedInstallments = 1
            });
        Assert.Equal(300m, advance.Amount);

        var transfer = await _db.StockDocumentService()
            .CreateBranchTransferDraftAsync(actor, new StockDocumentInput
            {
                DocType = StockDocumentTypes.Transfer, DocDate = DateTime.Today,
                BranchId = branch, ToBranchId = otherBranch,
                Lines =
                {
                    new StockDocumentLineInput
                    {
                        ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 2
                    }
                }
            });
        Assert.Equal(StockStatuses.Draft, transfer.Document.Status);

        // مرتجع من مصروف مخزني: مصروف بصنف ثم مرتجع منه.
        var stockExpense = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        ItemId = item.Id, UnitId = item.BaseUnitId,
                        WarehouseId = warehouse, Description = "شراء مخزني",
                        Quantity = 5, UnitPrice = 10
                    }
                }
            });
        await _db.OperatingExpenses().PostAsync(actor, stockExpense.Id);
        var stockLines = await _db.PurchaseReturns()
            .ListOperatingExpenseStockLinesAsync(actor, branch, null);
        var stockLine = stockLines.Single(l => l.ExpenseId == stockExpense.Id);
        var purchaseReturn = await _db.PurchaseReturns().CreateAsync(actor,
            new PurchaseReturnInput
            {
                BranchId = branch, DocDate = DateTime.Today, SupplierId = supplier.Id,
                SourceType = PurchaseReturnSourceTypes.OperatingExpense,
                OperatingExpenseId = stockExpense.Id,
                ReturnMethod = PurchaseReturnMethods.Supplier,
                Lines =
                {
                    new PurchaseReturnLineInput
                    {
                        OperatingExpenseLineId = stockLine.Id, ItemId = item.Id,
                        UnitId = item.BaseUnitId, WarehouseId = warehouse,
                        Quantity = 1, UnitPrice = 10,
                        SourceType = PurchaseReturnSourceTypes.OperatingExpense
                    }
                }
            });
        Assert.Equal(10m, purchaseReturn.TotalAmount);

        // تعريف السلفة: اسم مخصص، مبلغ غير معلّم بافتراضي 750 واسم عرض.
        await _db.BuiltinButtons().SaveAsync(actor, new BuiltinButtonDefinition
        {
            ButtonKey = BuiltinExpenseButtons.EmployeeAdvance,
            ShowInScreen = true,
            CustomName = "سلفة الفرع",
            Cells =
            {
                new BuiltinButtonCell
                {
                    ButtonKey = BuiltinExpenseButtons.EmployeeAdvance,
                    CellKey = "amount", Show = false, DefaultValue = "750",
                    Label = "قيمة السلفة"
                }
            }
        });
        var normal = await NormalUserAsync("1", branch);
        var forNormal = (await _db.BuiltinButtons().ListAsync(normal))
            .Single(d => d.ButtonKey == BuiltinExpenseButtons.EmployeeAdvance);
        Assert.Equal("سلفة الفرع", forNormal.CustomName);
        var amountCell = forNormal.Cell("amount");
        Assert.False(amountCell.Visible);
        Assert.Null(amountCell.DefaultValue);
        Assert.Null(amountCell.Label);

        // طلب مباشر بمبلغ آخر من بلا صلاحية الافتراضيات يعمل بالافتراضي.
        var forced = await _db.AdvanceService().CreateAsync(normal,
            new EmployeeAdvanceInput
            {
                BranchId = branch, EmployeeId = employeeId, TreasuryId = treasuryId,
                Amount = 10, DocDate = DateTime.Today, RequestedInstallments = 1
            });
        Assert.Equal(750m, forced.Amount);

        // إطفاء زر التسليم يرفض إنشاءه بطلب مباشر بلا صلاحية إعدادات.
        await _db.BuiltinButtons().SaveAsync(actor, new BuiltinButtonDefinition
        {
            ButtonKey = BuiltinExpenseButtons.CashHandover, ShowInScreen = false
        });
        var hidden = (await _db.BuiltinButtons().ListAsync(normal))
            .Single(d => d.ButtonKey == BuiltinExpenseButtons.CashHandover);
        Assert.False(hidden.ShowInScreen);
        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.TreasuryService().CreateCashHandoverAsync(normal, new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 50,
                DocDate = DateTime.Today
            }));
        Assert.Equal("validation.expense_button_hidden", error.Code);
    }
}
