using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحذير تصنيف بند المرتبات غير المعروف (منطق نقي): بند بتصنيف غير
/// استحقاق/خصم حُسب خصماً فيُنبَّه عليه مرة واحدة لكل بند في الدورة
/// باسمه وتصنيفه كما هو مدخل ومكان إصلاحه، وبنود سليمة التصنيف أو
/// غير مؤثرة في الصافي أو متحمَّلة من الشركة لا تنتج أي تحذير.
/// </summary>
public sealed class PayrollItemCategoryWarningTests
{
    private static PayrollItem Item(string category, bool affectsNet = true,
        bool employerBorne = false) => new()
    {
        Id = Guid.NewGuid(), Code = "X1", NameAr = "بدل سكن",
        NameEn = "Housing allowance", CategoryCode = category,
        AffectsNetSalary = affectsNet, EmployerBorne = employerBorne
    };

    [Theory]
    [InlineData("earning")]
    [InlineData("Earning")]
    [InlineData("deduction")]
    [InlineData("DEDUCTION")]
    public void Known_categories_need_no_warning(string category) =>
        Assert.False(PayrollItemCategoryWarning.NeedsWarning(Item(category)));

    [Theory]
    [InlineData("salary")]
    [InlineData("allowance")]
    [InlineData("")]
    [InlineData(" earning")]
    public void Unknown_categories_that_deduct_need_warning(string category) =>
        Assert.True(PayrollItemCategoryWarning.NeedsWarning(Item(category)));

    [Fact]
    public void Unknown_category_without_net_effect_needs_no_warning()
    {
        Assert.False(PayrollItemCategoryWarning.NeedsWarning(
            Item("salary", affectsNet: false)));
        Assert.False(PayrollItemCategoryWarning.NeedsWarning(
            Item("salary", employerBorne: true)));
    }

    [Fact]
    public void Warning_fires_once_per_item_across_employees()
    {
        var unknown = Item("salary");
        var known = Item("earning");
        var warned = new HashSet<Guid>();

        // موظفان فُعِّل لهما البند نفسه: تحذير واحد فقط.
        var first = PayrollItemCategoryWarning.SelectNew(
            new[] { unknown, known }, warned);
        var second = PayrollItemCategoryWarning.SelectNew(
            new[] { unknown, known }, warned);

        Assert.Single(first);
        Assert.Same(unknown, first[0]);
        Assert.Empty(second);
    }

    [Fact]
    public void No_unknown_items_no_warning()
    {
        var warned = new HashSet<Guid>();
        var selected = PayrollItemCategoryWarning.SelectNew(
            new[] { Item("earning"), Item("deduction") }, warned);
        Assert.Empty(selected);
        Assert.Empty(warned);
    }

    [Fact]
    public void Message_names_item_category_and_fix_screen()
    {
        var (ar, en) = PayrollItemCategoryWarning.Message(Item("salary"));
        Assert.Contains("بدل سكن", ar);
        Assert.Contains("salary", ar);
        Assert.Contains("خصماً", ar);
        Assert.Contains("بنود المرتبات", ar);
        Assert.Contains("Housing allowance", en);
        Assert.Contains("salary", en);
        Assert.Contains("deduction", en);
        Assert.Contains("Payroll Items", en);
    }
}
