using static Ubp.Core.Security.ActionCodes;

namespace Ubp.Core.Security;

/// <summary>شاشات موديول المرتبات وصلاحياتها التفصيلية (كل شاشة بصلاحيات منفصلة عن الأخرى).</summary>
public static partial class AppRegistry
{
    private static ScreenAction P(string code) => new(code, $"action.{code.ToLowerInvariant()}");

    private static IReadOnlyList<ScreenDefinition> PayrollScreens => new List<ScreenDefinition>
    {
        // القسم 1 — إدخالات وتشغيل المرتبات
        new(ScreenCodes.PayrollDashboard, "/payroll/dashboard", "Dashboard", "screen.payroll_dashboard",
            GroupPayrollEntries, new[] { P(View) }, "payroll.dashboard"),

        new(ScreenCodes.PayrollEmployees, "/payroll/employees", "Badge", "screen.payroll_employees",
            GroupPayrollEntries,
            new[] { P(ViewBasic), P(Register), P(CompleteData), P(Approve),
                    P(SensitiveEdit), P(FieldsManage), P(View) }, "payroll.employees"),

        new(ScreenCodes.PayrollAttendance, "/payroll/attendance", "AccessTime",
            "screen.payroll_attendance", GroupPayrollEntries,
            new[] { P(View), P(Create), P(Edit), P(Approve), P(Delete), P(Reopen) }, "payroll.attendance"),

        new(ScreenCodes.PayrollLeaves, "/payroll/leaves", "EventAvailable", "screen.payroll_leaves",
            GroupPayrollEntries,
            new[] { P(View), P(Create), P(Edit), P(Approve) }, "payroll.leaves"),

        new(ScreenCodes.PayrollLoans, "/payroll/loans", "AccountBalance", "screen.payroll_loans",
            GroupPayrollEntries, new[] { P(View), P(Create), P(Edit), P(Approve),
                                         P(AdvanceSourceControl), P(BranchDistribution) },
            "payroll.loans"),

        new(ScreenCodes.PayrollAdjustments, "/payroll/adjustments", "Tune", "screen.payroll_adjustments",
            GroupPayrollEntries, new[] { P(View), P(Create), P(Edit), P(Approve), P(Delete) },
            "payroll.adjustments"),

        new(ScreenCodes.PayrollOpeningBalances, "/payroll/opening-balances", "AccountBalanceWallet",
            "screen.payroll_opening_balances", GroupPayrollEntries,
            new[] { P(View), P(Create), P(Edit) }, "payroll.opening_balances"),

        new(ScreenCodes.PayrollRuns, "/payroll/runs", "Calculate", "screen.payroll_runs",
            GroupPayrollEntries,
            new[] { P(View), P(Create), P(Calculate), P(Edit), P(Approve), P(Post), P(Pay),
                    P(Reopen), P(Close), P(Override), P(Export), P(ViewDetail) }, "payroll.runs"),

        new(ScreenCodes.PayrollNetCalculation, "/payroll/net-calculation", "Calculate",
            "screen.payroll_net_calculation", GroupPayrollEntries,
            new[] { P(View), P(Simulate) }, "payroll.net_calculation"),

        new(ScreenCodes.PayrollGrossUp, "/payroll/gross-up", "Calculate",
            "screen.payroll_gross_up", GroupPayrollEntries,
            new[] { P(View), P(Calculate) }, "payroll.gross_up"),

        new(ScreenCodes.PayrollReviewApproval, "/payroll/review-approval", "FactCheck",
            "screen.payroll_review_approval", GroupPayrollEntries,
            new[] { P(View), P(Approve), P(Override), P(Calculate) }, "payroll.approval"),

        // إلغاء التسوية النهائية (المرحلة 4): صلاحية إلغاء مستقلة عن الاعتماد —
        // الإلغاء يعكس قيود الاعتماد ويستعيد الموظف، فلا يكفي فيه اعتمادٌ سابق.
        new(ScreenCodes.PayrollFinalSettlement, "/payroll/final-settlement", "Handshake",
            "screen.payroll_settlement", GroupPayrollEntries,
            new[] { P(View), P(Calculate), P(Approve), P(Pay), P(CancelEntry) },
            "payroll.settlement"),

        new(ScreenCodes.PayrollCalendars, "/payroll/calendars", "Event", "screen.payroll_calendars",
            GroupPayrollEntries, new[] { P(View) }, "payroll.calendars"),

        // القسم 2 — تقارير ومتابعة المرتبات
        new(ScreenCodes.PayrollReports, "/payroll/reports", "Assessment", "screen.payroll_reports",
            GroupPayrollReports, new[] { P(View), P(Export), P(Print) }, "payroll.reports"),

        new(ScreenCodes.PayrollAudit, "/payroll/audit", "History", "screen.payroll_audit",
            GroupPayrollReports, new[] { P(View) }, "payroll.audit"),

        new(ScreenCodes.PayrollAnnualTaxSettlement, "/payroll/annual-tax-settlement", "Summarize",
            "screen.payroll_annual_tax_settlement", GroupPayrollReports,
            new[] { P(View), P(Export) }, "payroll.annual_tax_settlement"),

        // القسم 3 — إعدادات المرتبات
        // إعداد المرتبات الأولي: خطوات الإعداد وحالتها وروابطها والإعداد
        // الجاهز بضغطة واحدة — تجميع وروابط وحالة فقط، بلا منطق منقول.
        new(ScreenCodes.PayrollSetup, "/payroll/setup", "Settings",
            "screen.payroll_setup", GroupPayrollSettings,
            new[] { P(View), P(Edit) }, "payroll.setup"),

        new(ScreenCodes.PayrollItems, "/payroll/items", "RequestQuote", "screen.payroll_items",
            GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.items"),

        new(ScreenCodes.PayrollItemPolicies, "/payroll/item-policies", "Rule",
            "screen.payroll_item_policies", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.item_policies"),

        new(ScreenCodes.PayrollGroups, "/payroll/groups", "Groups", "screen.payroll_groups",
            GroupPayrollSettings, new[] { P(View), P(Create), P(Edit) }, "payroll.groups"),

        new(ScreenCodes.PayrollAttendanceDevices, "/payroll/attendance-settings", "Fingerprint",
            "screen.payroll_attendance_devices",
            GroupPayrollSettings, new[] { P(View), P(Create), P(Edit) }, "payroll.attendance_devices"),

        new(ScreenCodes.PayrollFormulaRules, "/payroll/formula-rules", "Functions",
            "screen.payroll_formula_rules", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit), P(Approve) }, "payroll.formula_rules"),

        new(ScreenCodes.PayrollDataSourceMapping, "/payroll/data-mapping", "Schema",
            "screen.payroll_data_sources", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.data_sources"),

        new(ScreenCodes.PayrollDistributionRules, "/payroll/distribution-rules", "CallSplit",
            "screen.payroll_distribution", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.distribution"),

        new(ScreenCodes.PayrollTaxConfiguration, "/payroll/tax-config", "Percent",
            "screen.payroll_tax", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit), P(Approve) }, "payroll.tax"),

        new(ScreenCodes.PayrollTaxTreatments, "/payroll/tax-treatments", "Badge",
            "screen.payroll_tax_treatments", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.tax_treatments"),

        new(ScreenCodes.PayrollInsuranceStatuses, "/payroll/insurance-statuses", "Shield",
            "screen.payroll_insurance_statuses", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.insurance_statuses"),

        new(ScreenCodes.PayrollInsuranceConfiguration, "/payroll/insurance", "Shield",
            "screen.payroll_insurance", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit), P(Approve) }, "payroll.insurance"),

        new(ScreenCodes.PayrollHealthInsurance, "/payroll/health-insurance", "HealthAndSafety",
            "screen.payroll_health_insurance", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit), P(Approve) }, "payroll.health_insurance"),

        new(ScreenCodes.PayrollComprehensiveHealthStatuses, "/payroll/comprehensive-health-statuses", "HealthAndSafety",
            "screen.payroll_comprehensive_health_statuses", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.comprehensive_health_statuses"),

        // عمولات التنفيذ وأجر الجلسة (0287): إعدادات المحرك وقواعد الأصناف
        // واستثناءات الموظفين وقوائم المعلّقات وأنواع صرف الموظف.
        new(ScreenCodes.PayrollCommissions, "/payroll/commissions", "Payments",
            "screen.payroll_commissions", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit), P(Approve) }, "payroll.commissions"),

        // فحوصات ومخرجات المرتبات (0288): قواعد الفحوصات والبوابات
        // ونطاقات الأسعار وإعدادات المخرجات والفئات النقدية.
        new(ScreenCodes.PayrollValidationOutputs, "/payroll/validation-outputs",
            "FactCheck", "screen.payroll_validation_outputs", GroupPayrollSettings,
            new[] { P(View), P(Create), P(Edit) }, "payroll.validation_outputs")
    };

    /// <summary>
    /// روابط قائمة المرتبات (أسماء مستعارة لشاشات مسجلة — بلا شاشات أو صلاحيات جديدة):
    /// «حسابات ترحيل المرتبات» في قسم إعدادات المرتبات يشير إلى شاشة إعدادات المحاسبة.
    /// </summary>
    public static IReadOnlyList<MenuLinkDefinition> MenuLinks => new List<MenuLinkDefinition>
    {
        new("screen.payroll_posting_accounts", "Tune", GroupPayrollSettings,
            ScreenCodes.AccountingSettings)
    };
}
