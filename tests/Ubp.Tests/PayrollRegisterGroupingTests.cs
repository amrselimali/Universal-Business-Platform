using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تجميع بنود مختارة من الشاشة في عمود واحد بسجل المرتبات في تقارير
/// المرتبات: العمود المجمع عند موضع أول بند مختار، ومجموعه بإشارات
/// بنوده (استحقاق موجب وخصم سالب)، وغياب كل بنوده عند موظف شرطة
/// لا صفر، وبلا اختيار كل بند عموده كما في كشف الدورة.
/// </summary>
public sealed class PayrollRegisterGroupingTests
{
    private static PayrollResultColumns.Column Column(string code, string nature) =>
        new()
        {
            ItemCode = code,
            Representative = new PayrollResultDetail
            {
                ItemCode = code, ItemNameAr = code, ItemNature = nature
            },
            Kind = PayrollResultDetailDisplay.KindOf(new PayrollResultDetail
            {
                ItemCode = code, ItemNature = nature
            })
        };

    private static IReadOnlyList<PayrollResultColumns.Column> Columns() => new[]
    {
        Column("BASIC", PayrollItemNatures.Addition),
        Column("OVERTIME", PayrollItemNatures.Addition),
        Column("ABSENCE", PayrollItemNatures.Deduction),
        Column("NET_ITEM", PayrollItemNatures.Addition)
    };

    [Fact]
    public void Selected_items_collapse_into_one_column_at_first_position()
    {
        var display = PayrollResultColumns.BuildDisplay(
            Columns(), new[] { "OVERTIME", "ABSENCE" });

        Assert.Equal(3, display.Count);
        Assert.Equal("BASIC", display[0].Representative.ItemCode);
        Assert.True(display[1].IsGroup);
        Assert.Equal(new[] { "OVERTIME", "ABSENCE" },
            display[1].Items.Select(i => i.ItemCode));
        Assert.Equal("NET_ITEM", display[2].Representative.ItemCode);
    }

    [Fact]
    public void Grouped_total_is_signed_sum_and_absent_is_null()
    {
        var display = PayrollResultColumns.BuildDisplay(
            Columns(), new[] { "OVERTIME", "ABSENCE" });
        var group = display[1];
        var amounts = new Dictionary<string, decimal>
        {
            ["OVERTIME"] = 886.75m, ["ABSENCE"] = 200m
        };

        Assert.Equal(686.75m, PayrollResultColumns.DisplaySignedTotal(group,
            item => amounts.TryGetValue(item.ItemCode, out var amount)
                ? amount : null));
        Assert.Null(PayrollResultColumns.DisplaySignedTotal(group, _ => null));
    }

    [Fact]
    public void No_selection_keeps_every_item_its_own_column()
    {
        var display = PayrollResultColumns.BuildDisplay(Columns(), null);

        Assert.Equal(4, display.Count);
        Assert.All(display, column => Assert.False(column.IsGroup));
    }
}
