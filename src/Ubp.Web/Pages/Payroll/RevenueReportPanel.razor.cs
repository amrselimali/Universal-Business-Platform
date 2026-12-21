using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة تقرير الإيرادات ضمن تقارير المرتبات: إيراد تنفيذ كل موظف في
/// الفترة موزعاً على تصنيفات الأصناف، وإجماليات، وسطر إيراد نقدي
/// بإجمالي تحصيلات الفترة بمنطق نسبة الإدارة. الافتراضي فرع وفترة
/// متغيرات دورة المرتبات المختارة، وقابلان للتعديل يدوياً.
/// </summary>
public partial class RevenueReportPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public PayrollRun? Run { get; set; }

	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private PayrollRevenueReport? _report;
	private Guid? _branchId;
	private DateTime? _from;
	private DateTime? _to;
	private bool _busy;
	private IReadOnlyList<PayrollRevenueDetailLine>? _detail;
	private string _detailTitle = "";
	private Guid? _seededRunId;

	protected override async Task OnInitializedAsync()
	{
		if (Actor is not null)
			_branches = await BranchService.OptionsAsync(Actor);
		SeedFromRun();
	}

	protected override void OnParametersSet() => SeedFromRun();

	/// <summary>عند اختيار دورة جديدة: الفرع وفترة المتغيرات منها.</summary>
	private void SeedFromRun()
	{
		if (Run is null || Run.Id == _seededRunId) return;
		_seededRunId = Run.Id;
		_branchId = Run.BranchId ?? _branches.FirstOrDefault()?.Id;
		_from = Run.VariablesFrom.ToDateTime(TimeOnly.MinValue);
		_to = Run.VariablesTo.ToDateTime(TimeOnly.MinValue);
	}

	private async Task LoadAsync()
	{
		if (_branchId is not { } branchId)
		{ Snackbar.Add(T.T("payroll.reports.revenue_pick_branch"), Severity.Warning); return; }
		if (_from is null || _to is null || _from > _to)
		{ Snackbar.Add(T.T("payroll.reports.revenue_pick_period"), Severity.Warning); return; }
		_busy = true;
		_detail = null;
		try
		{
			var branch = _branches.FirstOrDefault(b => b.Id == branchId);
			_report = await Reporting.RevenueAsync(branchId, branch?.NameAr,
				DateOnly.FromDateTime(_from.Value),
				DateOnly.FromDateTime(_to.Value), actor: Actor);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	/// <summary>الضغط على خلية موظف × تصنيف يعرض سطور مصدر رقمها.</summary>
	private async Task ShowDetailAsync(PayrollRevenueRow row, PayrollRevenueColumn column)
	{
		if (_report is not { } report) return;
		try
		{
			_detail = await Reporting.RevenueDetailAsync(report.BranchId,
				report.From, report.To, row.EmployeeId, column.CategoryId, actor: Actor);
			var employee = row.IsSelfie
				? T.T("payroll.reports.selfie") : $"{row.Code} — {row.NameAr}";
			_detailTitle = $"{employee} · {column.NameAr}";
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task ExportAsync()
	{
		if (_report is not { } report) return;
		try
		{
			await JS.InvokeVoidAsync("ubpReports.saveFile",
				$"payroll-revenue-{report.From:yyyyMMdd}-{report.To:yyyyMMdd}.csv",
				"text/csv",
				Convert.ToBase64String(
					System.Text.Encoding.UTF8.GetBytes(report.ToCsv())));
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
