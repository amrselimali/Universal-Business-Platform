using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة «تنبيهات احتساب المرتبات» في إعداد المرتبات (0364): نصوص
/// يضيفها صاحب المشروع بنفسه ويفعّلها/يعطّلها، للشركة كلها أو لفرع
/// معين، وتظهر مفعّلة في تاب «تنبيهاتي» بملاحظات الدورة عند الاحتساب.
/// </summary>
public partial class CalculationAlertsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }

	private IReadOnlyList<PayrollCalculationAlert> _alerts =
		Array.Empty<PayrollCalculationAlert>();
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private PayrollCalculationAlert _new = new();
	private bool _busy;

	protected override async Task OnInitializedAsync()
	{
		if (Actor is not null)
			_branches = await Branching.EntitledOptionsAsync(Actor);
		await ReloadAsync();
	}

	private async Task ReloadAsync() => _alerts = await Alerts.ListAsync();

	private async Task AddAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Alerts.SaveAsync(_new, Actor);
			_new = new PayrollCalculationAlert();
			await ReloadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task SaveAsync(PayrollCalculationAlert alert)
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Alerts.SaveAsync(alert, Actor);
			await ReloadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task DeleteAsync(PayrollCalculationAlert alert)
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Alerts.DeleteAsync(alert.Id, Actor);
			await ReloadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
