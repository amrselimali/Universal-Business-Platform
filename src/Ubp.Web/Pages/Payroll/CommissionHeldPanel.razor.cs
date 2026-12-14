using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// قائمة متابعة عمولات معلّقة بحالة واحدة (0287): غير مدرجة أو غير
/// محصّلة، مع استبعاد صريح بصلاحية الاعتماد.
/// </summary>
public partial class CommissionHeldPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanApprove { get; set; }
	[Parameter] public string Status { get; set; } =
		PayrollCommissionEntryStatuses.HeldUnlisted;
	[Parameter] public string TitleKey { get; set; } = "";
	[Parameter] public string HintKey { get; set; } = "";

	private IReadOnlyList<PayrollCommissionEntry> _entries =
		Array.Empty<PayrollCommissionEntry>();
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync()
	{
		_busy = true;
		try { _entries = await Commissions.ListHeldAsync(Status, null); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task SetExcludedAsync(PayrollCommissionEntry entry, bool excluded)
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Commissions.SetEntryExcludedAsync(entry.Id, excluded, Actor);
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
