using Xunit;

namespace Ubp.Tests;

/// <summary>
/// طباعة الإيصال الحراري 80mm (2026-12-16): الإيصال الواحد كان يظهر
/// 6 صفحات في حوار الطباعة (XP-80C، ورق 80x297، هوامش None) لأن
/// الإخفاء بـ visibility ترك طول الصفحة كلها في التخطيط، ولم تكن
/// هناك قاعدة @page بمقاس الورقة والهوامش. الإصلاح شكل طباعة فقط:
/// صفحة مسماة 80mm بهوامش صفر للإيصال وحده، وجذر طباعة مستقل
/// يُخفى ما عداه بـ display:none، دون لمس طباعة التقارير.
/// </summary>
public sealed class ThermalReceiptPrintTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static string WwwRoot => Path.Combine(RepoRoot, "src", "Ubp.Web", "wwwroot");

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { WwwRoot }.Concat(parts).ToArray()));

    [Fact]
    public void Thermal_css_declares_named_80mm_page_with_zero_margins()
    {
        var css = Read("css", "thermal-print.css");

        Assert.Contains("@page ubp-thermal-receipt", css);
        Assert.Contains("size: 80mm auto;", css);
        Assert.Contains("margin: 0;", css);
        Assert.Contains("page: ubp-thermal-receipt;", css);
        // العرض القابل للطباعة في طابعات 80mm هو 72mm تقريباً.
        Assert.Contains("width: 72mm;", css);
    }

    [Fact]
    public void Thermal_print_hides_the_rest_of_the_page_by_display_not_visibility()
    {
        var css = Read("css", "thermal-print.css");

        // display:none حتى لا يترقّم طول الصفحة الأصلية صفحات فارغة.
        Assert.Contains("body.ubp-pos-print > *:not(.ubp-receipt-print-root)", css);
        Assert.Contains("display: none !important;", css);
        Assert.DoesNotContain("visibility: hidden", css);
        // جذر الطباعة مخفي على الشاشة، يظهر في الطباعة فقط.
        Assert.Contains(".ubp-receipt-print-root { display: none; }", css);
    }

    [Fact]
    public void Ubp_print_clones_receipt_and_injects_page_rule_for_this_print_only()
    {
        var js = Read("js", "pos.js");

        Assert.Contains("ubp-receipt-print-root", js);
        Assert.Contains("cloneNode(true)", js);
        // قاعدة الصفحة تُحقن وقت طباعة الإيصال وتُزال بعدها.
        Assert.Contains("@page { size: 80mm auto; margin: 0; }", js);
        Assert.Contains("pageStyle.remove()", js);
        Assert.Contains("root.remove()", js);
        // بلا إيصال في الصفحة: طباعة عادية كما كانت.
        Assert.Contains("if (!receipt) { window.print(); return; }", js);
    }

    [Fact]
    public void Report_printing_is_untouched_by_the_thermal_rules()
    {
        var appCss = Read("app.css");
        var shiftJs = Read("js", "shift.js");

        // قاعدة الإيصال القديمة بالإخفاء البصري أُزيلت من app.css.
        Assert.DoesNotContain("body.ubp-pos-print * { visibility: hidden; }", appCss);
        // قواعد طباعة التقارير كما هي.
        Assert.Contains(".ubp-print-hide { display: none !important; }", appCss);
        Assert.Contains(".ubp-print-report .ubp-table", appCss);
        // مسار طباعة الشفت/التقارير لا يعرف شيئاً عن الحراري.
        Assert.DoesNotContain("80mm", shiftJs);
        Assert.DoesNotContain("ubp-pos-print", shiftJs);
    }

    [Fact]
    public void Thermal_css_is_linked_after_app_css()
    {
        var app = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "Ubp.Web", "Components", "App.razor"));

        var appCssAt = app.IndexOf("app.css?v=", StringComparison.Ordinal);
        var thermalAt = app.IndexOf("css/thermal-print.css?v=", StringComparison.Ordinal);
        Assert.True(appCssAt >= 0 && thermalAt > appCssAt,
            "thermal-print.css must load after app.css");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
