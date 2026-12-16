using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// شاشة إعداد المرتبات الأولي: خطوات الإعداد بالترتيب مع حالة كل خطوة
/// (تم/ناقص) وأعدادها وروابط شاشاتها، والإعداد الجاهز بضغطة واحدة الذي
/// يعرض ما سيتغير ويطلب تأكيداً قبل الكتابة في الإعدادات القائمة.
/// تجميع وروابط وحالة فقط — لا منطق حساب منقول من شاشاته.
/// </summary>
public partial class Setup
{
	private IReadOnlyList<PayrollSetupStep> _steps = Array.Empty<PayrollSetupStep>();
	private IReadOnlyList<PayrollSetupPreviewItem>? _preview;
	private bool _busy;
	private bool _applied;

	protected override string ScreenCode => ScreenCodes.PayrollSetup;

	/// <summary>زر الإعداد الجاهز: تعديل هذه الشاشة أو تعديل الشاشات المعنية كلها.</summary>
	private bool CanPreset => Can(ActionCodes.Edit)
		|| (Can(ScreenCodes.PayrollAttendance, ActionCodes.Edit)
			&& Can(ScreenCodes.PayrollItemPolicies, ActionCodes.Edit)
			&& Can(ScreenCodes.PayrollValidationOutputs, ActionCodes.Edit)
			&& Can(ScreenCodes.PayrollCommissions, ActionCodes.Edit));

	protected override async Task OnLoadAsync() =>
		_steps = await PayrollSetup.GetStepsAsync(Actor!);

	private async Task PreviewAsync()
	{
		_busy = true;
		try
		{
			_preview = await PayrollSetup.PreviewPresetAsync(Actor!);
			_applied = false;
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task ApplyAsync()
	{
		_busy = true;
		try
		{
			_preview = await PayrollSetup.ApplyPresetAsync(Actor!);
			_applied = true;
			_steps = await PayrollSetup.GetStepsAsync(Actor!);
			Snackbar.Add(T.T("payroll.setup.preset_applied"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private void CancelPreview() => _preview = null;

	/// <summary>وسيط نص بند المعاينة: قيمة التقريب لبندي التقريب، والعدد لغيرهما.</summary>
	private static object PreviewArg(PayrollSetupPreviewItem item) =>
		item.Code is PayrollSetupPreviewCodes.NetRounding
			or PayrollSetupPreviewCodes.NetRoundingOn
			? item.Value.ToString("0.##")
			: item.Count;

	/// <summary>روابط شاشات كل خطوة (مسار + مفتاح ترجمة لاسم الرابط).</summary>
	private static IReadOnlyList<(string Route, string LabelKey)> LinksFor(string code) =>
		code switch
		{
			PayrollSetupStepCodes.ItemsPolicies => new[]
			{
				("/payroll/items", "screen.payroll_items"),
				("/payroll/item-policies", "screen.payroll_item_policies")
			},
			PayrollSetupStepCodes.Employees => new[]
			{
				("/payroll/employees", "screen.payroll_employees")
			},
			PayrollSetupStepCodes.Shifts => new[]
			{
				("/payroll/attendance-settings", "screen.payroll_attendance_devices"),
				("/payroll/employees", "screen.payroll_employees")
			},
			PayrollSetupStepCodes.AttendanceRules => new[]
			{
				("/payroll/attendance-settings", "screen.payroll_attendance_devices"),
				("/payroll/item-policies", "screen.payroll_item_policies")
			},
			PayrollSetupStepCodes.Commissions => new[]
			{
				("/payroll/commissions", "screen.payroll_commissions")
			},
			PayrollSetupStepCodes.Validation => new[]
			{
				("/payroll/validation-outputs", "screen.payroll_validation_outputs")
			},
			PayrollSetupStepCodes.NetRounding => new[]
			{
				("/payroll/validation-outputs", "screen.payroll_validation_outputs")
			},
			_ => new[] { ("/roles", "payroll.setup.step_permissions_link") }
		};

	/// <summary>تفصيل أعداد الخطوة من البيانات الفعلية.</summary>
	private string DetailFor(PayrollSetupStep step)
	{
		var c = step.Counts;
		return step.Code switch
		{
			PayrollSetupStepCodes.ItemsPolicies => T.T(
				"payroll.setup.detail_items_policies", c.ActiveItems, c.ActivePolicies),
			PayrollSetupStepCodes.Employees => T.T(
				"payroll.setup.detail_employees", c.ApprovedEmployees,
				c.ActiveEmployees, c.EmployeesWithActiveItems),
			PayrollSetupStepCodes.Shifts => T.T(
				"payroll.setup.detail_shifts", c.ActiveShifts,
				c.AssignedEmployees, c.ActiveEmployees),
			PayrollSetupStepCodes.AttendanceRules => T.T(
				"payroll.setup.detail_attendance_rules", c.ShiftsWithCommonRules,
				c.ActiveShifts,
				T.T(c.MissingDayEnabled
					? "payroll.setup.on" : "payroll.setup.off")),
			PayrollSetupStepCodes.Commissions => T.T(
				"payroll.setup.detail_commissions",
				T.T(c.CommissionEngineEnabled
					? "payroll.setup.on" : "payroll.setup.off"),
				c.ActiveCommissionRules, c.ActiveCommissionExceptions),
			PayrollSetupStepCodes.Validation => T.T(
				"payroll.setup.detail_validation", c.EnabledChecks, c.TotalChecks),
			PayrollSetupStepCodes.NetRounding => T.T(
				c.NetRoundingEnabled && c.NetRoundingStep > 0
					? "payroll.setup.detail_net_rounding_on"
					: "payroll.setup.detail_net_rounding_off",
				c.NetRoundingStep.ToString("0.##")),
			_ => T.T("payroll.setup.detail_permissions",
				c.PermissionScreensGranted, c.PermissionScreensTotal)
		};
	}
}
