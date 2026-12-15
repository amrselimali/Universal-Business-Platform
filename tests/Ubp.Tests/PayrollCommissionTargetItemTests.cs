using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0299 — توجيه مبلغ قاعدة العمولة إلى بند مرتبات مستقل: القاعدة الفائزة
/// تحمل بندها، والغياب يبقى على البند العام (توافق خلفي)، والتجميع يوزع
/// المبالغ على البنود بلا تغيير في الإجمالي ولا في أي قاعدة حساب.
/// </summary>
public sealed class PayrollCommissionTargetItemTests
{
    private static readonly DateOnly ExecutionDate = new(2026, 12, 1);
    private static readonly Guid TargetItemId =
        Guid.Parse("0199d2b1-0000-7000-8000-000000000001");
    private static readonly Guid SecondItemId =
        Guid.Parse("0199d2b1-0000-7000-8000-000000000002");
    private static readonly Guid GeneralItemId =
        Guid.Parse("0199d2b1-0000-7000-8000-000000000003");

    private static PayrollCommissionItemRule ItemRule(Guid? payrollItemId = null) => new()
    {
        Method = PayrollCommissionMethods.Revenue, ProfitPercent = 100m,
        EmployeePercent = 10m, IsActive = true, PayrollItemId = payrollItemId
    };

    private static PayrollCommissionCategoryRule CategoryRule(Guid? payrollItemId = null) => new()
    {
        Method = PayrollCommissionMethods.Revenue, ProfitPercent = 100m,
        EmployeePercent = 10m, IsActive = true, PayrollItemId = payrollItemId,
        EffectiveFrom = new DateOnly(2026, 1, 1)
    };

    private static PayrollCommissionEntry Entry(decimal amount, Guid? payrollItemId) =>
        new()
        {
            Amount = amount, PayrollItemId = payrollItemId,
            Status = PayrollCommissionEntryStatuses.Included,
            ExecutionDate = ExecutionDate
        };

    [Fact]
    public void Item_rule_target_item_reaches_the_resolved_rule()
    {
        var resolved = PayrollCommissionResolution.Resolve(
            ItemRule(TargetItemId), null, null, null, ExecutionDate);
        Assert.NotNull(resolved);
        Assert.Equal(TargetItemId, resolved!.PayrollItemId);
        Assert.Equal(TargetItemId, resolved.ToEffectiveRule().PayrollItemId);
    }

    [Fact]
    public void Category_rule_target_item_reaches_the_resolved_rule()
    {
        var resolved = PayrollCommissionResolution.Resolve(
            null, CategoryRule(TargetItemId), null, null, ExecutionDate);
        Assert.NotNull(resolved);
        Assert.Equal(TargetItemId, resolved!.PayrollItemId);
    }

    [Fact]
    public void Rule_without_a_target_keeps_the_general_item()
    {
        // قاعدة قديمة بلا بند: النتيجة null فيبقى مبلغها على البند العام.
        var resolved = PayrollCommissionResolution.Resolve(
            ItemRule(), null, null, null, ExecutionDate);
        Assert.NotNull(resolved);
        Assert.Null(resolved!.PayrollItemId);
    }

    [Fact]
    public void Category_form_keeps_the_target_item_when_editing()
    {
        var form = PayrollCommissionRuleForm.FromCategoryRule(CategoryRule(TargetItemId));
        Assert.Equal(TargetItemId, form.PayrollItemId);
        var rule = new PayrollCommissionCategoryRule();
        PayrollCommissionRuleForm.ApplyToCategoryRule(form, rule);
        Assert.Equal(TargetItemId, rule.PayrollItemId);
    }

    [Fact]
    public void Grouping_splits_amounts_per_target_item()
    {
        var totals = PayrollCommissionTargets.Group(
            new[] { Entry(60m, TargetItemId), Entry(40m, null) }, GeneralItemId);
        Assert.Equal(60m, totals[TargetItemId]);
        Assert.Equal(40m, totals[GeneralItemId]);
        Assert.Equal(100m, totals.Values.Sum());
    }

    [Fact]
    public void Grouping_merges_rules_that_share_a_target_item()
    {
        var totals = PayrollCommissionTargets.Group(
            new[] { Entry(25m, TargetItemId), Entry(15m, TargetItemId), Entry(10m, SecondItemId) },
            GeneralItemId);
        Assert.Equal(40m, totals[TargetItemId]);
        Assert.Equal(10m, totals[SecondItemId]);
        Assert.False(totals.ContainsKey(GeneralItemId));
    }

    [Fact]
    public void Grouping_skips_unbound_entries_when_no_general_item_is_set()
    {
        // بلا بند عام (محرك معطّل) لا يُنشأ مفتاح وهمي؛ المبالغ الموجَّهة وحدها تُجمع.
        var totals = PayrollCommissionTargets.Group(
            new[] { Entry(30m, TargetItemId), Entry(20m, null) }, null);
        Assert.Single(totals);
        Assert.Equal(30m, totals[TargetItemId]);
    }

    [Fact]
    public void Migration_adds_the_target_column_to_both_rule_tables()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null
               && !File.Exists(Path.Combine(root.FullName, "UniversalBusinessPlatform.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var script = Path.Combine(root!.FullName, "src", "Ubp.Infrastructure",
            "Migrations", "Scripts", "0299_payroll_commission_rule_target_item.sql");
        var text = File.ReadAllText(script);
        Assert.Contains("payroll_commission_item_rules", text, StringComparison.Ordinal);
        Assert.Contains("payroll_commission_category_rules", text, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS payroll_item_id", text,
            StringComparison.Ordinal);
    }
}

/// <summary>0300 — إصلاح ثغرات البند المستهدف الثلاثة.</summary>
public sealed class PayrollCommissionTargetFixTests
{
    private static string ReadRepoFile(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null
               && !File.Exists(Path.Combine(root.FullName, "UniversalBusinessPlatform.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(
            new[] { root!.FullName }.Concat(parts).ToArray()));
    }

    [Fact]
    public void Migration_stores_target_item_on_the_ledger_entry()
    {
        var text = ReadRepoFile("src", "Ubp.Infrastructure", "Migrations", "Scripts",
            "0300_payroll_commission_entry_target_item.sql");
        Assert.Contains("payroll_commission_entries", text, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS payroll_item_id", text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Amount_detail_filters_entries_by_the_clicked_item()
    {
        var text = ReadRepoFile("src", "Ubp.Application", "Services",
            "PayrollAmountDetailService.Commissions.cs");
        Assert.Contains("COALESCE(e.payroll_item_id, @GeneralCommissionItemId) = @ItemId",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void Basis_excludes_cells_of_all_commission_items()
    {
        var general = Guid.NewGuid();
        var target = Guid.NewGuid();
        PayrollItem Item(Guid id, string code) => new()
        {
            Id = id, Code = code, CategoryCode = "earning",
            AffectsNetSalary = true
        };
        var items = new[] { Item(general, "COMM"), Item(target, "LASER_COMM") };
        var employeeItems = items.Select(i => new PayrollEmployeeItem
        {
            PayrollItemId = i.Id, Amount = 500m, IsActive = true
        }).ToList();
        var basis = PayrollManualItems.ComputeBasis(items, employeeItems,
            Array.Empty<PayrollItemPolicy>(), new DateOnly(2026, 12, 1), 1m,
            new HashSet<Guid> { general, target });
        Assert.Equal(0m, basis.ContractGross);
        Assert.Empty(basis.CellInputs);
    }
}
