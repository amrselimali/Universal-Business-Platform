using System.Collections;
using System.Reflection;
using Ubp.Core.Security;
using Ubp.Web.Components.Layout;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// رابط «حسابات ترحيل المرتبات» في قسم إعدادات المرتبات: اسم مستعار لشاشة إعدادات
/// المحاسبة — بلا شاشة مسجلة جديدة وبلا صلاحية جديدة، وظهوره محكوم بصلاحية عرض
/// الشاشة الهدف نفسها (ACCOUNTING_SETTINGS).
/// </summary>
public sealed class PayrollMenuLinkTests
{
    [Fact]
    public void Registry_loads_without_duplicate_key()
    {
        // ByCode يُبنى بـ ToDictionary — أي كود مكرر كان رمى عند تهيئة النوع.
        Assert.Equal(AppRegistry.Screens.Count, AppRegistry.ByCode.Count);
        Assert.Single(AppRegistry.Screens, s => s.Code == ScreenCodes.AccountingSettings);
        Assert.Equal("/accounting/settings",
            AppRegistry.ByCode[ScreenCodes.AccountingSettings].Route);
    }

    [Fact]
    public void Exactly_one_menu_link_to_accounting_settings_in_payroll_settings()
    {
        var links = AppRegistry.MenuLinks;
        Assert.Single(links);
        var link = links[0];
        Assert.Equal("screen.payroll_posting_accounts", link.TitleKey);
        Assert.Equal(AppRegistry.GroupPayrollSettings, link.GroupKey);
        Assert.Equal(ScreenCodes.AccountingSettings, link.TargetCode);
    }

    [Fact]
    public void ResolveRoute_returns_target_route_only_when_target_is_visible()
    {
        var link = AppRegistry.MenuLinks[0];

        Assert.Equal("/accounting/settings",
            link.ResolveRoute(new HashSet<string> { ScreenCodes.AccountingSettings }));
        Assert.Null(link.ResolveRoute(new HashSet<string>()));
        Assert.Null(link.ResolveRoute(new HashSet<string> { ScreenCodes.PayrollDashboard }));
        // إزالة الهدف من مجموعة ظاهرة كاملة — الرابط يختفي.
        var allButTarget = AppRegistry.Screens.Select(s => s.Code)
            .Where(c => c != ScreenCodes.AccountingSettings).ToHashSet();
        Assert.Null(link.ResolveRoute(allButTarget));
    }

    [Fact]
    public void Link_registers_no_screen_and_no_permission()
    {
        Assert.DoesNotContain(AppRegistry.Screens,
            s => s.TitleKey == "screen.payroll_posting_accounts");
        Assert.DoesNotContain(AppRegistry.AllActions(), a =>
            a.Code.Contains("payroll_posting_accounts", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(AppRegistry.Screens,
            s => s.Code == "PAYROLL_POSTING_ACCOUNTS");
    }

    [Fact]
    public void Payroll_settings_screens_unchanged()
    {
        var codes = AppRegistry.Screens
            .Where(s => s.GroupKey == AppRegistry.GroupPayrollSettings)
            .Select(s => s.Code).ToArray();
        Assert.Equal(new[]
        {
            ScreenCodes.PayrollItems, ScreenCodes.PayrollItemPolicies, ScreenCodes.PayrollGroups,
            ScreenCodes.PayrollAttendanceDevices,
            ScreenCodes.PayrollFormulaRules,
            ScreenCodes.PayrollDataSourceMapping, ScreenCodes.PayrollDistributionRules,
            ScreenCodes.PayrollTaxConfiguration, ScreenCodes.PayrollTaxTreatments,
            ScreenCodes.PayrollInsuranceStatuses,
            ScreenCodes.PayrollInsuranceConfiguration,
            ScreenCodes.PayrollHealthInsurance, ScreenCodes.PayrollComprehensiveHealthStatuses,
            ScreenCodes.PayrollCommissions, ScreenCodes.PayrollValidationOutputs
        }, codes);
    }

    [Fact]
    public void NavMenu_shows_link_last_in_payroll_settings_only_with_accounting_permission()
    {
        var allVisible = AppRegistry.Screens.Select(s => s.Code).ToList();
        var withAccounting = ReadGroups(new NavMenu { VisibleScreens = allVisible });
        var withoutAccounting = ReadGroups(new NavMenu
        {
            VisibleScreens = allVisible.Where(c => c != ScreenCodes.AccountingSettings).ToList()
        });

        var settingsWith = Group(withAccounting, AppRegistry.GroupPayrollSettings);
        var settingsWithout = Group(withoutAccounting, AppRegistry.GroupPayrollSettings);

        // العدد مشتق من سجل الشاشات فلا يكسر الاختبار عند إضافة شاشة إعدادات جديدة.
        var settingsCount = AppRegistry.Screens
            .Count(s => s.GroupKey == AppRegistry.GroupPayrollSettings);

        // بلا صلاحية محاسبة: القسم كما هو وبلا رابط.
        Assert.Equal(settingsCount, settingsWithout.Count);
        Assert.DoesNotContain(settingsWithout, e => e.TitleKey == "screen.payroll_posting_accounts");

        // بصلاحية محاسبة: الرابط يظهر آخر القسم ويشير لمسار إعدادات المحاسبة فعلاً.
        Assert.Equal(settingsCount + 1, settingsWith.Count);
        Assert.Equal(settingsWithout, settingsWith.Take(settingsCount).ToList());
        var link = settingsWith[settingsCount];
        Assert.Equal("screen.payroll_posting_accounts", link.TitleKey);
        Assert.Equal("/accounting/settings", link.Route);

        // شاشة إعدادات المحاسبة نفسها ما زالت في مجموعتها الأصلية (الرابط اسم مستعار لا نقل).
        var accounting = Group(withAccounting, AppRegistry.GroupAccounting);
        Assert.Contains(accounting, e =>
            e.Route == "/accounting/settings" && e.TitleKey == "screen.accounting_settings");
    }

    [Fact]
    public void NavMenu_other_groups_unchanged_by_link_visibility()
    {
        var allVisible = AppRegistry.Screens.Select(s => s.Code).ToList();
        var withAccounting = ReadGroups(new NavMenu { VisibleScreens = allVisible });
        var withoutAccounting = ReadGroups(new NavMenu
        {
            VisibleScreens = allVisible.Where(c => c != ScreenCodes.AccountingSettings).ToList()
        });

        foreach (var (title, _) in withAccounting)
        {
            if (title is AppRegistry.GroupPayrollSettings or AppRegistry.GroupAccounting) continue;
            Assert.Equal(Group(withoutAccounting, title), Group(withAccounting, title));
        }
        // مجموعة المحاسبة نفسها تفقد شاشة الإعدادات فقط عند غياب الصلاحية — لا أثر للرابط عليها.
        Assert.Equal(
            Group(withAccounting, AppRegistry.GroupAccounting)
                .Where(e => e.Route != "/accounting/settings").ToList(),
            Group(withoutAccounting, AppRegistry.GroupAccounting));
    }

    private static List<(string TitleKey, string Route)> Group(
        List<(string TitleKey, List<(string TitleKey, string Icon, string Route)> Entries)> groups,
        string titleKey) =>
        groups.First(g => g.TitleKey == titleKey).Entries
            .Select(e => (e.TitleKey, e.Route)).ToList();

    /// <summary>قراءة خاصية Groups الخاصة في NavMenu عبر reflection (لا bUnit في المشروع).</summary>
    private static List<(string TitleKey, List<(string TitleKey, string Icon, string Route)> Entries)>
        ReadGroups(NavMenu menu)
    {
        var prop = typeof(NavMenu).GetProperty("Groups",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("NavMenu.Groups not found");
        var groups = (IEnumerable)prop.GetValue(menu)!;
        var result = new List<(string, List<(string, string, string)>)>();
        foreach (var group in groups)
        {
            var groupType = group.GetType();
            var title = (string)groupType.GetProperty("TitleKey")!.GetValue(group)!;
            var entries = (IEnumerable)groupType.GetProperty("Entries")!.GetValue(group)!;
            var list = new List<(string, string, string)>();
            foreach (var entry in entries)
            {
                var entryType = entry.GetType();
                list.Add((
                    (string)entryType.GetProperty("TitleKey")!.GetValue(entry)!,
                    (string)entryType.GetProperty("Icon")!.GetValue(entry)!,
                    (string)entryType.GetProperty("Route")!.GetValue(entry)!));
            }
            result.Add((title, list));
        }
        return result;
    }
}
