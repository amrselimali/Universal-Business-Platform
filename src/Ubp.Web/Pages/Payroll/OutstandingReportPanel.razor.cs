using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة تقرير القروض والجزاءات المستحقة ضمن تقارير المرتبات
/// (صلاحية PAYROLL_REPORTS عرضاً وتصديراً): فلاتر الفرع والموظف
/// ونوع البند والحالة — الافتراضي المستحق والمتأخر فقط — وإجماليات،
/// وتصدير CSV بنفس الأعمدة والصفوف المعروضة. لا تحتاج دورة مرتبات:
/// المستحقات قائمة بذاتها من مصدر خصم الدورات نفسه.
/// </summary>
public partial class OutstandingReportPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }

	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private PayrollOutstandingReport? _report;
	private Guid? _branchId;
	private Guid? _employeeId;
	private string _kind = PayrollOutstandingKinds.All;
	private string _status = PayrollOutstandingStatuses.Due;
	private bool _busy;

	protected override async Task OnInitializedAsync()
	{
		if (Actor is null) return;
		_branches = await BranchService.OptionsAsync(Actor);
		await LoadEmployeesAsync();
	}

	/// <summary>تغيير الفرع يعيد قائمة الموظفين ويمسح اختياراً لم يعد فيها.</summary>
	private async Task SelectBranchAsync(Guid? branchId)
	{
		_branchId = branchId;
		await LoadEmployeesAsync();
		if (_employeeId is { } employeeId &&
			_employees.All(e => e.Id != employeeId))
			_employeeId = null;
	}

	private async Task LoadEmployeesAsync()
	{
		if (Actor is null) return;
		try
		{
			_employees = await MasterData.EmployeeBranchOptionsAsync(Actor, _branchId);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task LoadAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			_report = await Reporting.OutstandingDeductionsAsync(Actor,
				new PayrollOutstandingFilter
				{
					BranchId = _branchId, EmployeeId = _employeeId,
					Kind = _kind, Status = _status
				});
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private string KindLabel(string kind) => T.T(kind == PayrollOutstandingKinds.Penalty
		? "payroll.reports.outstanding_kind_penalty"
		: "payroll.reports.outstanding_kind_loan");

	private string StatusLabel(string status) =>
		T.T($"payroll.reports.outstanding_status_{status}");

	private async Task ExportAsync()
	{
		if (_report is not { } report) return;
		try
		{
			var labels = new PayrollOutstandingCsvLabels(
				T.T("common.code"), T.T("common.employee"), T.T("common.branch"),
				T.T("payroll.reports.outstanding_kind"),
				T.T("payroll.reports.outstanding_doc_no"),
				T.T("payroll.reports.outstanding_doc_date"),
				T.T("payroll.reports.outstanding_total"),
				T.T("payroll.reports.outstanding_paid"),
				T.T("payroll.reports.outstanding_remaining"),
				T.T("payroll.reports.outstanding_next_installment"),
				T.T("payroll.reports.outstanding_next_due"),
				T.T("payroll.reports.outstanding_overdue_amount"),
				T.T("common.status"), T.T("payroll.reports.totals"),
				KindLabel, StatusLabel);
			await JS.InvokeVoidAsync("ubpReports.saveFile",
				$"payroll-outstanding-{report.AsOf:yyyyMMdd}.csv",
				"text/csv",
				Convert.ToBase64String(
					System.Text.Encoding.UTF8.GetBytes(report.ToCsv(labels))));
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
