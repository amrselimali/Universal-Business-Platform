using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة نطاقات سعر وحدة التنفيذ لكل صنف (0288).</summary>
public partial class PriceRangesPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<ItemOption> Items { get; set; } =
		Array.Empty<ItemOption>();

	private IReadOnlyList<PayrollItemPriceRange> _ranges =
		Array.Empty<PayrollItemPriceRange>();
	private PayrollItemPriceRange _edit = new();
	private Guid? _itemId;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync() => _ranges = await Validation.ListPriceRangesAsync();

	private void Edit(PayrollItemPriceRange range)
	{
		_itemId = range.ItemId;
		_edit = new PayrollItemPriceRange
		{
			ItemId = range.ItemId, MinPrice = range.MinPrice,
			MaxPrice = range.MaxPrice, IsEnabled = range.IsEnabled
		};
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			_edit.ItemId = _itemId ?? Guid.Empty;
			await Validation.SavePriceRangeAsync(_edit, Actor);
			await LoadAsync();
			_edit = new PayrollItemPriceRange();
			_itemId = null;
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task DeleteAsync(PayrollItemPriceRange range)
	{
		if (Actor is null) return;
		try
		{
			await Validation.DeletePriceRangeAsync(range.ItemId, Actor);
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
