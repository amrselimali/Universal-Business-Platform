using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>جزء من مكوّن الدورات (تقسيم لسقف 300 سطر).</summary>
public partial class Runs
{
	private async Task CancelRunAsync(PayrollRun run)
	{
		var dialog = await DialogService.ShowAsync<CancelRunDialog>(T.T("payroll.runs.cancel"));
		var result = await dialog.Result;
		if (result is not { Canceled: false }) return;
		var reason = result.Data as string;
		try
		{
			var cancelled = await PayrollRuns.TransitionAsync(run.Id, run.Version,
				PayrollRunStatuses.Cancelled, null, Actor, reason: reason);
			_runs = await PayrollRuns.ListAsync();
			if (_selectedRun?.Id == run.Id) _selectedRun = cancelled;
			Snackbar.Add(T.T("payroll.runs.cancel_success"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private string _reopenReason = "";
	private Guid? _payEmployeeId;
	private string _payMethod = "";
	private decimal _payAmount;
	private IReadOnlyList<TreasuryMethod> _payMethods = Array.Empty<TreasuryMethod>();
	private string _payBulkMethod = "";
	private DateTime? _payBulkDate = DateTime.Today;
	private DateTime? _payDate = DateTime.Today;

	private async Task ReopenAsync()
	{
		if (_selectedRun is null || Actor is null) return;
		try
		{
			_selectedRun = await PayrollRuns.ReopenAsync(_selectedRun.Id, _selectedRun.Version,
				_reopenReason, Actor);
			_runs = await PayrollRuns.ListAsync();
			Snackbar.Add("تم إعادة فتح الدورة للحساب.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task PayEmployeeAsync()
	{
		if (_selectedRun is null || _payEmployeeId is not { } employeeId)
		{
			Snackbar.Add("اختر موظفاً للصرف.", Severity.Warning);
			return;
		}
		try
		{
			var paid = await PayrollRuns.PayEmployeeAsync(_selectedRun.Id, employeeId, _payMethod,
				_payAmount, Actor, _payDate);
			_selectedRun = await PayrollRuns.GetAsync(_selectedRun.Id);
			_runs = await PayrollRuns.ListAsync();
			await RefreshDraftPaymentFlagsAsync();
			_payments = await PayrollRuns.ListPaymentsAsync(_selectedRun!.Id);
			Snackbar.Add($"تم صرف {paid:N2}", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
