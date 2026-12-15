using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0291 — لوحة نسبة الإدارة: الحقول لازم تحدّث القيمة أثناء الكتابة (Immediate)
/// فلا يحتاج المستخدم مغادرة الخانة (blur) قبل ضغط «حفظ»، وإلا حُفظت القيمة
/// القديمة (وقعت فعلياً: 0 و2 بدل 2 و1).
/// </summary>
public sealed class PayrollAdminRateInputTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepoRoot, "src", "Ubp.Web", "Pages", "Payroll", relativePath));

    private static string FieldTag(string markup, string component)
    {
        var index = markup.IndexOf("<" + component, StringComparison.Ordinal);
        Assert.True(index >= 0, $"{component} not found in the panel.");
        var end = markup.IndexOf("/>", index, StringComparison.Ordinal);
        Assert.True(end > index, $"{component} tag is not self-closed.");
        return markup[index..end];
    }

    [Fact]
    public void Percent_field_updates_while_typing()
    {
        var tag = FieldTag(Read("BranchAdminRatesPanel.razor"), "MudNumericField");
        Assert.Contains("Immediate=\"true\"", tag);
        Assert.Contains("@bind-Value=\"_percent\"", tag);
    }

    [Fact]
    public void Effective_date_field_updates_without_leaving_the_field()
    {
        var tag = FieldTag(Read("BranchAdminRatesPanel.razor"), "MudDatePicker");
        Assert.Contains("Immediate=\"true\"", tag);
        Assert.Contains("@bind-Date=\"_effectiveFrom\"", tag);
    }

    [Fact]
    public void Save_sends_the_bound_values_not_a_stale_copy()
    {
        var code = Read("BranchAdminRatesPanel.razor.cs");
        Assert.Contains("Percent = _percent", code);
        Assert.Contains("EffectiveFrom = _effectiveFrom is null", code);
    }

    [Theory]
    [InlineData("CommissionRulesPanel.razor", 4)]
    [InlineData("CommissionExceptionsPanel.razor", 2)]
    [InlineData("BranchAdminRatesPanel.razor", 2)]
    public void Every_numeric_field_in_the_commissions_panels_commits_while_typing(
        string file, int expected)
    {
        var markup = Read(file);
        var fields = markup.Split("MudNumericField").Length - 1
                     + (markup.Split("MudDatePicker").Length - 1);
        Assert.Equal(expected, fields);
        Assert.Equal(expected, markup.Split("Immediate=\"true\"").Length - 1);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
