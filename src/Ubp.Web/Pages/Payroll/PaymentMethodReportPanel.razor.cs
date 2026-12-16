using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Application.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة تقرير تجميع المرتبات حسب طريقة السداد (0309): تجميع الدفعات على
/// الطريقة والخزينة والفرع لفترة مختارة، بإجماليات وعدد الدفعات وتصدير CSV.
/// لا تعرض أي بيانات موظف.
/// </summary>
public partial class PaymentMethodReportPanel
{
	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public PayrollRun? Run { get; set; }

	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private PayrollPaymentMethodReport? _report;
	private Guid? _branchId;
	private DateTime? _from;
	private DateTime? _to;
	private bool _busy;
	private Guid? _seededRunId;

	protected override async Task OnInitializedAsync()
	{
		if (Actor is not null) _branches = await BranchService.OptionsAsync(Actor);
		SeedFromRun();
		if (_from is null)
		{
			_from = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
			_to = DateTime.Today;
		}
	}

	protected override void OnParametersSet() => SeedFromRun();

	private void SeedFromRun()
	{
		if (Run is null || Run.Id == _seededRunId) return;
		_seededRunId = Run.Id;
		_branchId = Run.BranchId;
		_from = Run.SalaryFrom.ToDateTime(TimeOnly.MinValue);
		_to = Run.SalaryTo.ToDateTime(TimeOnly.MinValue);
	}

	private async Task LoadAsync()
	{
		if (Actor is null || _from is null || _to is null || _from > _to) return;
		_busy = true;
		try
		{
			_report = await Reporting.PaymentMethodSummaryAsync(Actor, _branchId,
				DateOnly.FromDateTime(_from.Value), DateOnly.FromDateTime(_to.Value));
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task ExportAsync()
	{
		if (_report is not { } report) return;
		try
		{
			await JS.InvokeVoidAsync("ubpReports.saveFile",
				$"payroll-payment-methods-{report.From:yyyyMMdd}-{report.To:yyyyMMdd}.csv",
				"text/csv",
				Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(report.ToCsv())));
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
