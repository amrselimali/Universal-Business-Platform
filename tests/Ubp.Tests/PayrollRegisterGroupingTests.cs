using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تجميع بنود مختارة من الشاشة بسجل المرتبات في تقارير المرتبات:
/// عمود التجميع عند موضع أول بند منه، ومجموعه بإشارات بنوده
/// (استحقاق موجب وخصم سالب)، وغياب كل بنوده عند موظف شرطة لا صفر،
/// وبلا تجميع كل بند عموده كما في كشف الدورة. ومن 0310 أكثر من
/// عمود تجميع ببنود متعددة، والبند لا يدخل عمودين.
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

    [Fact]
    public void Two_grouping_columns_each_at_first_item_position()
    {
        var display = PayrollResultColumns.BuildDisplay(Columns(), new[]
        {
            new PayrollReportGrouping
            {
                Name = "إضافات", ItemCodes = new() { "BASIC", "OVERTIME" }
            },
            new PayrollReportGrouping
            {
                Name = "خصومات وبدلات",
                ItemCodes = new() { "ABSENCE", "NET_ITEM" }
            }
        });

        Assert.Equal(2, display.Count);
        Assert.All(display, c => Assert.True(c.IsGroup));
        Assert.Equal("إضافات", display[0].Label);
        Assert.Equal(new[] { "BASIC", "OVERTIME" },
            display[0].Items.Select(i => i.ItemCode));
        Assert.Equal("خصومات وبدلات", display[1].Label);
        Assert.Equal(new[] { "ABSENCE", "NET_ITEM" },
            display[1].Items.Select(i => i.ItemCode));
    }

    [Fact]
    public void Two_grouping_columns_signed_totals_and_detail_sums()
    {
        var display = PayrollResultColumns.BuildDisplay(Columns(), new[]
        {
            new PayrollReportGrouping
            {
                Name = "أ", ItemCodes = new() { "BASIC", "OVERTIME" }
            },
            new PayrollReportGrouping
            {
                Name = "ب", ItemCodes = new() { "ABSENCE", "NET_ITEM" }
            }
        });
        var amounts = new Dictionary<string, decimal>
        {
            ["BASIC"] = 5000m, ["OVERTIME"] = 886.75m,
            ["ABSENCE"] = 200m, ["NET_ITEM"] = 100m
        };
        decimal? AmountOf(PayrollResultColumns.Column item) =>
            amounts.TryGetValue(item.ItemCode, out var a) ? a : null;

        // مجموع موقع لكل عمود، وتفصيله سطراً لكل بند يقفل عليه.
        Assert.Equal(5886.75m,
            PayrollResultColumns.DisplaySignedTotal(display[0], AmountOf));
        Assert.Equal(-100m,
            PayrollResultColumns.DisplaySignedTotal(display[1], AmountOf));
        foreach (var column in display)
            Assert.Equal(
                PayrollResultColumns.DisplaySignedTotal(column, AmountOf),
                column.Items.Sum(i => PayrollResultColumns.SignedAmount(
                    i, amounts[i.ItemCode])));
    }

    [Fact]
    public void Item_in_two_groupings_is_rejected_and_never_doubled()
    {
        var groups = new[]
        {
            new PayrollReportGrouping
            {
                Name = "أ", ItemCodes = new() { "BASIC", "OVERTIME" }
            },
            new PayrollReportGrouping
            {
                Name = "ب", ItemCodes = new() { "OVERTIME", "ABSENCE" }
            }
        };

        var ex = Assert.Throws<AppException>(() =>
            PayrollReportGroupingRules.Normalize(groups));
        Assert.Equal("payroll.reports.group_item_duplicate", ex.Code);

        // ودفاعياً في العرض: البند المكرر يبقى في أول عمود فقط.
        var display = PayrollResultColumns.BuildDisplay(Columns(), groups);
        Assert.Equal(1, display.Count(c => c.Items.Any(
            i => i.ItemCode == "OVERTIME")));
    }

    [Fact]
    public void Payslip_two_grouping_lines_with_detail_summing()
    {
        var lines = new[]
        {
            new PayrollPayslipRow { ItemCode = "BASIC", Amount = 5000m },
            new PayrollPayslipRow { ItemCode = "OVERTIME", Amount = 886.75m },
            new PayrollPayslipRow { ItemCode = "ABSENCE", Amount = -200m },
            new PayrollPayslipRow { ItemCode = "NET_ITEM", Amount = 100m }
        };
        var display = PayrollPayslipGrouping.Group(lines, new[]
        {
            new PayrollReportGrouping
            {
                Name = "إضافات", ItemCodes = new() { "BASIC", "OVERTIME" }
            },
            new PayrollReportGrouping
            {
                Name = "أخرى", ItemCodes = new() { "ABSENCE", "NET_ITEM" }
            }
        });

        Assert.Equal(2, display.Count);
        Assert.Equal(5886.75m, display[0].Amount);
        Assert.Equal(-100m, display[1].Amount);
        Assert.All(display, row => Assert.Equal(row.Amount,
            row.GroupedLines.Sum(l => l.Amount)));
        Assert.Equal(lines.Sum(l => l.Amount), display.Sum(r => r.Amount));
    }

    [Fact]
    public void Grouping_query_round_trips_multiple_groups()
    {
        var groups = new[]
        {
            new PayrollReportGrouping
            {
                Name = "إضافات", ItemCodes = new() { "BASIC", "OVERTIME" }
            },
            new PayrollReportGrouping
            {
                Name = "أخرى", ItemCodes = new() { "ABSENCE" }
            }
        };

        var decoded = PayrollReportGroupingQuery.Decode(
            Uri.UnescapeDataString(
                PayrollReportGroupingQuery.Encode(groups)!));

        Assert.Equal(2, decoded.Count);
        Assert.Equal("إضافات", decoded[0].Name);
        Assert.Equal(new[] { "BASIC", "OVERTIME" }, decoded[0].ItemCodes);
        Assert.Equal(new[] { "ABSENCE" }, decoded[1].ItemCodes);
    }
}
