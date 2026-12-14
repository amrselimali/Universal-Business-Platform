using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة إعدادات محرك العمولات وأجر الجلسة داخل شاشة العمولات (0287).</summary>
public partial class CommissionSettingsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<PayrollItem> PayrollItems { get; set; } =
		Array.Empty<PayrollItem>();

	private PayrollCommissionSettings _settings = new();
	private bool _busy;

	protected override async Task OnInitializedAsync() =>
		_settings = await Commissions.GetSettingsAsync();

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Commissions.SaveSettingsAsync(_settings, Actor);
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
