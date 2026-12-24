using System.Linq;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// توزيع شاشات الحضور (2026-12-06): «إعدادات الحضور» تضم ماكينات البصمة وربط أكواد
/// الموظفين والمزامنة عبر الإنترنت + سياسات الحضور والانصراف + قاعدة خصم الغياب والإضافي،
/// وشاشة «الحضور والانصراف» تضم التسجيل اليدوي واستيراد البصمة (Pull أون لاين + Excel).
/// </summary>
public sealed class AttendanceScreensLayoutTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static string PayrollPages => Path.Combine(RepoRoot, "src", "Ubp.Web", "Pages", "Payroll");

    [Fact]
    public void Attendance_settings_screen_reuses_the_granted_devices_permission()
    {
        var screen = AppRegistry.ByCode[ScreenCodes.PayrollAttendanceDevices];

        Assert.Equal("/payroll/attendance-settings", screen.Route);
        Assert.Equal(AppRegistry.GroupPayrollSettings, screen.GroupKey);
        // الكود والمفتاح محفوظان فلا يفقد أي دور منحه القائم على شاشة الأجهزة.
        Assert.Equal("screen.payroll_attendance_devices", screen.TitleKey);
        Assert.Contains(ActionCodes.View, screen.Actions.Select(a => a.Code));
    }

    [Fact]
    public void Attendance_settings_page_hosts_devices_and_shift_policies_only()
    {
        var page = Read("AttendanceSettings.razor");

        Assert.Contains("@page \"/payroll/attendance-settings\"", page);
        // المسار القديم محفوظ كاسم بديل فلا تنكسر الروابط المحفوظة.
        Assert.Contains("@page \"/payroll/attendance-devices\"", page);
        Assert.Contains("<AttendanceDevicePanel", page);
        Assert.Contains("<AttendanceShiftPanel", page);
        // قاعدة خصم الغياب والإضافة أُلغيت ونُقلت كل قواعدها إلى الوردية (0276).
        Assert.DoesNotContain("<AttendanceRulePanel", page);
        Assert.False(File.Exists(Path.Combine(PayrollPages, "AttendanceRulePanel.razor")));
    }

    [Fact]
    public void Attendance_page_keeps_manual_entry_and_gains_pull_and_excel_import()
    {
        var page = Read("Attendance.razor");

        Assert.Contains("@page \"/payroll/attendance\"", page);
        Assert.Contains("SaveAsync", page);
        Assert.Contains("<AttendanceImportPanel", page);
        // الورديات وقاعدة الغياب انتقلتا إلى إعدادات الحضور.
        Assert.DoesNotContain("سياسات الحضور والانصراف", page);
        Assert.DoesNotContain("قاعدة خصم الغياب والإضافي", page);
    }

    [Fact]
    public void Import_panel_exposes_pull_button_next_to_excel_import()
    {
        var panel = Read("AttendanceImportPanel.razor");

        Assert.Contains("PullAsync", panel);
        Assert.Contains("استيراد أون لاين (Pull)", panel);
        Assert.Contains("OnImportFileAsync", panel);
        Assert.Contains(".xlsx,.csv", panel);
    }

    [Fact]
    public void Devices_panel_no_longer_hosts_the_excel_import_and_has_no_page_route()
    {
        Assert.False(File.Exists(Path.Combine(PayrollPages, "AttendanceDevices.razor")));

        var panel = Read("AttendanceDevicePanel.razor");
        Assert.DoesNotContain("@page", panel);
        Assert.DoesNotContain("OnImportFileAsync", panel);
        // ربط أكواد الموظفين انتقل إلى شاشة الموظف.
        Assert.DoesNotContain("SaveMappingAsync", panel);
        Assert.DoesNotContain("UpsertMappingAsync", panel);
        Assert.Contains("SaveDeviceAsync", panel);
        Assert.Contains("SaveAndCloseAsync", panel);
    }

    [Fact]
    public void Device_manage_area_saves_the_edits_then_closes_again()
    {
        var panel = Read("AttendanceDevicePanel.razor");
        Assert.Contains("حفظ التعديلات", panel);
        Assert.Contains("CloseManage", panel);
        Assert.Contains("Icons.Material.Filled.Close", panel);

        var code = Read("AttendanceDevicePanel.razor.cs");
        Assert.Contains("private async Task SaveAndCloseAsync()", code);
        Assert.Contains("private void CloseManage()", code);
        Assert.Contains("_selected = null;", code);
    }

    [Fact]
    public void Shifts_panel_edits_a_registered_shift_in_place()
    {
        var panel = Read("AttendanceShiftPanel.razor");
        Assert.Contains("EditShiftAsync", panel);
        Assert.Contains("تحديث الوردية", panel);
        Assert.Contains("CancelEdit", panel);
        // أساسان مستقلان (0273) + قواعد العطلة والمفتاحان (0275).
        Assert.Contains("سياسات الحضور والانصراف", panel);
        Assert.Contains("أساس حساب التأخير/الغياب", panel);
        Assert.Contains("أساس حساب الإضافي", panel);
        Assert.Contains("AttendanceShiftBases.Appointments", panel);
        Assert.Contains("BasisLabel(context.LateBasis)", panel);
        Assert.Contains("BasisLabel(context.OvertimeBasis)", panel);
        Assert.Contains("WeekendSummary(context)", panel);
        // الإسناد وتطبيق القواعد انتقلا إلى شاشة الموظف.
        Assert.DoesNotContain("AssignShiftAsync", panel);
        Assert.DoesNotContain("ApplyShiftAsync", panel);

        var code = Read("AttendanceShiftPanel.razor.cs");
        Assert.Contains("_editingId", code);
        Assert.Contains("Id = _editingId ?? Guid.NewGuid()", code);
        Assert.Contains("LateBasis = _shiftLateBasis", code);
        Assert.Contains("OvertimeBasis = _shiftOvertimeBasis", code);
    }

    [Fact]
    public void Attendance_page_has_branch_employee_times_run_window_and_filters()
    {
        var page = Read("Attendance.razor");
        Assert.Contains("تسجيل يومية حضور (يدوي)", page);
        Assert.Contains("MudAutocomplete", page);              // بحث الموظف
        Assert.Contains("SearchEntryEmployees", page);
        Assert.Contains("MudTimePicker", page);                // من / إلى بدل ساعات العمل
        Assert.Contains("فترة المتغيرات من دورة المرتبات", page);
        Assert.Contains("فلترة بالفرع", page);
        Assert.Contains("فلترة بالموظف", page);
        // فلترة الموظفين اختيار متعدد مع «الكل» — لا بحث مفرد.
        Assert.Contains("MultiSelection=\"true\"", page);
        Assert.Contains("SelectAllText=\"الكل\"", page);
        Assert.Contains("_filterEmployeeIds", page);
        Assert.Contains("من تاريخ", page);
        Assert.Contains("إلى تاريخ", page);
        Assert.Contains("ساعات الإضافي", page);
        Assert.Contains("ساعات التأخير", page);
        Assert.Contains("أيام الغياب", page);
        Assert.Contains("EditRow", page);
        Assert.Contains("<AttendanceImportPanel", page);       // الاستيراد داخل جزء اليوميات

        // زر تطبيق قواعد الوردية على الفترة المعروضة جنب اعتماد اليوميات.
        Assert.Contains("تطبيق قواعد الوردية على الفترة المعروضة", page);
        Assert.Contains("ApplyShiftRulesAsync", page);
        Assert.Contains("@inject PayrollShiftService Shifts", page);

        var code = Read("Attendance.razor.cs");
        Assert.Contains("Shifts.ApplyForPeriodAsync", code);
        Assert.Contains("ListAttendanceDaysAsync", code);
        Assert.Contains("ListRunWindowsAsync", code);
        Assert.Contains("PayrollAttendanceHours.FromTimes", code);
    }

    [Fact]
    public void Device_panel_has_excel_column_mapping_dialog_with_column_ids()
    {
        var panel = Read("AttendanceDevicePanel.razor");
        Assert.Contains("ربط أعمدة إكسل البصمة بأعمدة النظام", panel);
        Assert.Contains("OpenColumnMappingAsync", panel);

        var dialog = Read("AttendanceColumnMappingDialog.razor");
        Assert.Contains("AttendanceFileImportFields.All", dialog);      // أعمدة النظام المطلوبة
        Assert.Contains("ColumnId", dialog);                            // رقم/ID عمود الملف
        Assert.Contains("أعمدة الملف وأرقامها", dialog);
        Assert.Contains("عمود المصدر (ID — الاسم)", dialog);
        Assert.Contains("حفظ الربط", dialog);

        var code = Read("AttendanceColumnMappingDialog.razor.cs");
        Assert.Contains("PreviewAsync", code);                          // استخراج الترويسة من الشيت
        Assert.Contains("UpsertImportProfileAsync", code);              // حفظ الربط للماكينة
        Assert.Contains("MissingRequired", code);
    }

    [Fact]
    public void Shift_panel_owns_all_attendance_rules_and_the_singleton_rule_is_gone()
    {
        var shiftPanel = Read("AttendanceShiftPanel.razor");
        Assert.Contains("حضور العطلة → ساعات إضافي", shiftPanel);
        Assert.Contains("معامل يوم العطلة", shiftPanel);
        Assert.Contains("PayrollWeekendMultiplierModes.Double", shiftPanel);
        Assert.Contains("PayrollWeekendMultiplierModes.Overtime", shiftPanel);
        Assert.Contains("PayrollWeekendMultiplierModes.Normal", shiftPanel);
        Assert.Contains("_shiftOvertimeEnabled", shiftPanel);
        Assert.Contains("_shiftLatenessEnabled", shiftPanel);
        // أسعار وتقويم القاعدة الملغاة صارت هنا أيضاً (0276).
        Assert.Contains("تفعيل خصم الغياب", shiftPanel);
        Assert.Contains("أساس احتساب الخصم", shiftPanel);
        Assert.Contains("معامل الإضافي", shiftPanel);
        Assert.Contains("تنسيب الشهر الجزئي", shiftPanel);
        Assert.Contains("أيام عطلة نهاية الأسبوع", shiftPanel);
        Assert.Contains("ShiftHoursPerDay", shiftPanel);

        var shiftCode = Read("AttendanceShiftPanel.razor.cs");
        Assert.Contains("WeekendAsOvertime = _shiftWeekendAsOvertime", shiftCode);
        Assert.Contains("WeekendMultiplierMode = _shiftWeekendMultiplierMode", shiftCode);
        Assert.Contains("OvertimeEnabled = _shiftOvertimeEnabled", shiftCode);
        Assert.Contains("LatenessDeductionEnabled = _shiftLatenessEnabled", shiftCode);
        Assert.Contains("AbsenceDeductionEnabled = _shiftAbsenceEnabled", shiftCode);
        Assert.Contains("AbsenceBasis = _shiftAbsenceBasis", shiftCode);
        Assert.Contains("OvertimeMultiplier = _shiftOvertimeMultiplier", shiftCode);
        Assert.Contains("ProrationMethod = _shiftProrationMethod", shiftCode);
        Assert.Contains("WeekendDays = PayrollWeekendDays.Format(_shiftWeekendDays)", shiftCode);

        // القاعدة الواحدة (payroll_attendance_settings) أُلغيت شاشةً وكوداً (0276).
        Assert.False(File.Exists(Path.Combine(PayrollPages, "AttendanceRulePanel.razor")));
        Assert.False(File.Exists(Path.Combine(PayrollPages, "AttendanceRulePanel.razor.cs")));
    }

    [Fact]
    public void Employee_screen_owns_shift_assignment_and_device_employee_codes()
    {
        Assert.Contains("<EmployeeAttendanceLinkPanel", Read("Employees.razor"));

        var panel = Read("EmployeeAttendanceLinkPanel.razor");
        Assert.Contains("AssignAsync", panel);
        Assert.Contains("ApplyRulesAsync", panel);
        Assert.Contains("SaveDeviceCodeAsync", panel);

        var code = Read("EmployeeAttendanceLinkPanel.razor.cs");
        Assert.Contains("ListMappingsByEmployeeAsync", code);
        Assert.Contains("Shifts.AssignAsync", code);
        Assert.Contains("Shifts.ApplyAsync", code);
    }

    private static string Read(string file) =>
        File.ReadAllText(Path.Combine(PayrollPages, file));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
