using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة الفئات النقدية لتفصيل صرف النقدية (0288).</summary>
public partial class DenominationsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }

	private IReadOnlyList<PayrollCashDenomination> _denominations =
		Array.Empty<PayrollCashDenomination>();
	private PayrollCashDenomination _edit = new() { IsEnabled = true };
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync() =>
		_denominations = await Validation.ListDenominationsAsync();

	private void Edit(PayrollCashDenomination denomination) => _edit =
		new PayrollCashDenomination
		{
			Id = denomination.Id, Value = denomination.Value,
			LabelAr = denomination.LabelAr, LabelEn = denomination.LabelEn,
			SortOrder = denomination.SortOrder, IsEnabled = denomination.IsEnabled
		};

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Validation.SaveDenominationAsync(_edit, Actor);
			await LoadAsync();
			_edit = new PayrollCashDenomination { IsEnabled = true };
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task DeleteAsync(PayrollCashDenomination denomination)
	{
		if (Actor is null) return;
		try
		{
			await Validation.DeleteDenominationAsync(denomination.Id, Actor);
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
