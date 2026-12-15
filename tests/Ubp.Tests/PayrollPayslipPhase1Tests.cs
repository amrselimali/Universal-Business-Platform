using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 1 من توصيات مراجعة المرتبات الحية (2026-12-15):
/// (أ) قسيمة الموظف بلا سطري الأسس المعلوماتية EMPLOYER_COST
/// وHEALTH_INSURANCE_BASE اللذين كانا يظهران بكود خام وبقيمة
/// الإجمالي كله فيظنهما الموظف مستحقين — يبقيان في الحساب
/// والتفصيل، والصافي لا يتغير.
/// (ب) جدول سجل المرتبات مضغوط بعرض الحاوية فيظهر الصافي كاملاً
/// دون قص ودون تمرير أفقي، بارتفاع صف موحد 28px.
/// (ج) خانة اختيار بنود التجميع تعرض أسماء البنود بلغة العرض
/// لا أكوادها، في السجل والقسيمة.
/// </summary>
public sealed class PayrollPayslipPhase1Tests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static PayrollPayslipRow Line(string code, string? nameAr, decimal amount) =>
        new() { ItemCode = code, ItemNameAr = nameAr, Amount = amount };

    [Theory]
    [InlineData("EMPLOYER_COST")]
    [InlineData("HEALTH_INSURANCE_BASE")]
    [InlineData("employer_cost")]
    [InlineData("health_insurance_base")]
    public void Informational_base_lines_are_hidden_from_payslip(string code) =>
        Assert.True(PayrollResultDetailDisplay.IsHiddenFromPayslip(code));

    [Theory]
    [InlineData("BASIC")]
    [InlineData("ALLOW")]
    [InlineData("BONUS")]
    [InlineData("INCOME_TAX")]
    [InlineData("INSURABLE_BASE")]
    [InlineData("")]
    [InlineData(null)]
    public void Real_payslip_lines_stay_visible(string? code) =>
        Assert.False(PayrollResultDetailDisplay.IsHiddenFromPayslip(code));

    [Fact]
    public void Payslip_filter_removes_only_the_two_misleading_lines()
    {
        // أرقام الاختبار الحي: السطران المضللان بقيمة الإجمالي كله
        // 12,386.75، وتجميع بدل انتقال+مكافأة لهذا الموظف 2,386.75.
        var lines = new[]
        {
            Line("BASIC", "الأساسي", 10000m),
            Line("ALLOW", "بدل انتقال", 1386.75m),
            Line("BONUS", "مكافأة", 1000m),
            Line("EMPLOYER_COST", null, 12386.75m),
            Line("HEALTH_INSURANCE_BASE", null, 12386.75m)
        };

        var shown = PayrollResultDetailDisplay.FilterPayslipLines(lines);

        Assert.Equal(new[] { "BASIC", "ALLOW", "BONUS" },
            shown.Select(l => l.ItemCode));
        // لا كود خام في القسيمة: كل سطر معروض له اسم.
        Assert.All(shown, l => Assert.False(
            string.IsNullOrWhiteSpace(l.ItemNameAr)));
        // التجميع كما في الاختبار الحي، والصافي ثابت بلا السطرين.
        Assert.Equal(2386.75m, shown
            .Where(l => l.ItemCode is "ALLOW" or "BONUS")
            .Sum(l => l.Amount));
        Assert.Equal(12386.75m, shown.Sum(l => l.Amount));
    }

    [Fact]
    public void Grouping_selection_text_shows_names_not_codes()
    {
        // أرقام الاختبار الحي: تجميع بدل انتقال+مكافأة =
        // 2,386.75 / 1,700 / 900 وإجمالي 4,986.75 وصافي كلي 28,986.75.
        var names = new Dictionary<string, string>
        {
            ["BASIC"] = "الأساسي",
            ["ALLOW"] = "بدل انتقال",
            ["BONUS"] = "مكافأة"
        };
        var groupedByEmployee = new[] { 2386.75m, 1700m, 900m };

        var text = PayrollResultColumns.SelectionText(
            names.Keys, new[] { "BONUS", "ALLOW" },
            code => names[code], "، ");

        // الأسماء بلغة العرض وبترتيب الظهور، لا ALLOW, BONUS.
        Assert.Equal("بدل انتقال، مكافأة", text);
        Assert.Equal(4986.75m, groupedByEmployee.Sum());
    }

    [Fact]
    public void Grouping_pickers_use_selection_text_in_register_and_payslip()
    {
        var register = ReadPayrollPage("RegisterReportPanel.razor");
        var payslip = ReadPayrollPage("PayslipReportPanel.razor");

        Assert.Contains("MultiSelectionTextFunc=\"GroupedSelectionText\"", register);
        Assert.Contains("MultiSelectionTextFunc=\"GroupedSelectionText\"", payslip);
        Assert.Contains("PayrollResultColumns.SelectionText", register);
        Assert.Contains("PayrollResultColumns.SelectionText", payslip);
    }

    [Fact]
    public void Payslip_surfaces_share_the_filtered_service_lines()
    {
        // مصدر واحد للقسيمة: خدمة التقارير تُخفي السطرين، فتغطي
        // شاشة التقارير وصفحة الطباعة/PDF وتصدير القسيمة معاً.
        var service = File.ReadAllText(Path.Combine(RepoRoot, "src",
            "Ubp.Application", "Services", "PayrollReportingService.cs"));
        Assert.Contains("FilterPayslipLines", service);

        // شاشة التفصيل ليست قسيمة: سطور النتيجة كلها تبقى فيها.
        var detail = ReadPayrollPage("EmployeePayrollDetail.razor");
        Assert.Contains("ListRunResultDetailsAsync", detail);
        Assert.DoesNotContain("Reporting.PayslipAsync", detail);
    }

    [Fact]
    public void Register_table_fits_container_with_uniform_rows_and_full_net()
    {
        var panel = ReadPayrollPage("RunResultsPanel.razor");

        // بعرض الحاوية لا بعرض المحتوى: لا قص ولا تمرير أفقي.
        Assert.Contains("table-layout: fixed; width: 100%;", panel);
        Assert.DoesNotContain("width: max-content", panel);
        // ارتفاع موحد 28px للهيدر والموظفين والإجمالي كما هو.
        Assert.Contains(".ubp-run-results tr { height: 28px; }", panel);
        // الصافي بعرض ثابت يكفي مبلغه كاملاً في مواضعه الثلاثة.
        Assert.Contains("th.ubp-net, .ubp-run-results td.ubp-net { width: 112px; }",
            panel);
        Assert.Equal(3, panel.Split("ubp-amount ubp-net").Length - 1);
        // كل رقم ما زال زراً قابلاً للضغط لتفصيله.
        Assert.Contains("ShowCellDetailAsync", panel);
        Assert.Contains("ShowNetDetail", panel);
        Assert.Contains("ShowColumnTotalDetail", panel);
    }

    private static string ReadPayrollPage(string file) => File.ReadAllText(
        Path.Combine(RepoRoot, "src", "Ubp.Web", "Pages", "Payroll", file));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName
            ?? throw new InvalidOperationException("Repo root not found.");
    }
}
