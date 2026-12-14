using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة إعدادات مخرجات المرتبات (0288).</summary>
public partial class OutputSettingsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<PayrollItem> PayrollItems { get; set; } =
		Array.Empty<PayrollItem>();
	[Parameter] public IReadOnlyList<Account> Accounts { get; set; } =
		Array.Empty<Account>();

	private PayrollOutputSettings _settings = new();
	private HashSet<Guid> _groupIds = new();
	private bool _busy;

	protected override async Task OnInitializedAsync()
	{
		_settings = await Validation.GetOutputSettingsAsync();
		_groupIds = (await Validation.ListGroupItemIdsAsync()).ToHashSet();
	}

	private void ToggleGroupItem(Guid itemId, bool selected)
	{
		if (selected) _groupIds.Add(itemId);
		else _groupIds.Remove(itemId);
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Validation.SaveOutputSettingsAsync(_settings, _groupIds, Actor);
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
