namespace Ubp.Core.Security;

public sealed record ScreenAction(string Code, string TitleKey);

public sealed record ScreenDefinition(
    string Code,
    string Route,
    string Icon,
    string TitleKey,
    string GroupKey,
    IReadOnlyList<ScreenAction> Actions,
    string? PermissionGroup = null)
{
    /// <summary>
    /// مفتاح الصلاحية المعلن: accounting.accounts.create_root للمحاسبة،
    /// وللشاشات القديمة يبقى SCREEN/ACTION كما هو في قاعدة البيانات.
    /// </summary>
    public string PermissionKey(string actionCode) =>
        PermissionGroup is null
            ? $"{Code}/{actionCode}"
            : $"{PermissionGroup}.{actionCode.ToLowerInvariant()}";
}

/// <summary>
/// إدخال قائمة «رابط/اسم مستعار»: يظهر في القائمة باسم وأيقونة ومجموعة خاصة به،
/// لكنه يشير إلى شاشة مسجلة أصلاً (TargetCode) دون تسجيل شاشة أو صلاحية جديدة؛
/// فظهوره محكوم بصلاحية عرض الشاشة الهدف نفسها، ولا يراه مستخدم بلا تلك الصلاحية.
/// </summary>
public sealed record MenuLinkDefinition(
    string TitleKey,
    string Icon,
    string GroupKey,
    string TargetCode)
{
    /// <summary>مسار الشاشة الهدف إن كانت ظاهرة للمستخدم ولها مسار ثابت (بلا ‎{...}‎)، وإلا null.</summary>
    public string? ResolveRoute(IReadOnlySet<string> visibleScreenCodes)
    {
        if (!visibleScreenCodes.Contains(TargetCode)) return null;
        return AppRegistry.ByCode.TryGetValue(TargetCode, out var target) && !target.Route.Contains('{')
            ? target.Route
            : null;
    }
}

public static partial class AppRegistry
{
    public const string GroupMain = "group.main";
    public const string GroupDefinitions = "group.definitions";
    public const string GroupSecurity = "group.security";
    public const string GroupSystem = "group.system";
    public const string GroupInventory = "group.inventory";
    public const string GroupPartners = "group.partners";
    public const string GroupReports = "group.reports";
    public const string GroupAccounting = "group.accounting";
    public const string GroupSales = "group.sales";
    public const string GroupEmployeeManagement = "group.employee_management";
    public const string GroupPayrollEntries = "group.payroll_entries";
    public const string GroupPayrollReports = "group.payroll_reports";
    public const string GroupPayrollSettings = "group.payroll_settings";

    private static ScreenAction A(string code) => new(code, $"action.{code.ToLowerInvariant()}");

}
