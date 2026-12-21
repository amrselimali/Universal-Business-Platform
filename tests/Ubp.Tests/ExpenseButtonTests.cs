using Ubp.Core.Models;
using Ubp.Core.Results;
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

    [Fact]
    public async Task Custom_button_saves_expense_with_its_account_and_cells_only()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("BTN-B-1", "فرع أزرار 1");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier, new PartnerInput
        { Code = "BTN-S-1", NameAr = "مورد أزرار 1" });
        var otherSupplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "BTN-S-2", NameAr = "مورد آخر 1" });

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

        // خلية مورد غير معرفة في الزر: قيمتها المرسلة لا تُقرأ.
        var expense = await _db.ExpenseButtons().CreateExpenseAsync(actor, button.Id,
            new CustomExpenseInput
            {
                BranchId = branch,
                Amount = 250,
                SupplierId = otherSupplier.Id,
                EmployeeId = Guid.NewGuid()
            });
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
}
