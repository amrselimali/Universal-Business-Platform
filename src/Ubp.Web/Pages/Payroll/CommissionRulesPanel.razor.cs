using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة قواعد عمولة الأصناف داخل شاشة العمولات (0287).</summary>
public partial class CommissionRulesPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<ItemOption> Items { get; set; } =
		Array.Empty<ItemOption>();

	private IReadOnlyList<PayrollCommissionItemRule> _rules =
		Array.Empty<PayrollCommissionItemRule>();
	private PayrollCommissionItemRule _edit = new();
	private Guid? _itemId;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync() => _rules = await Commissions.ListRulesAsync();

	private string MethodLabel(string method) => method switch
	{
		PayrollCommissionMethods.Quantity => T.T("payroll.commissions.method_quantity"),
		PayrollCommissionMethods.Both => T.T("payroll.commissions.method_both"),
		_ => T.T("payroll.commissions.method_revenue")
	};

	private void New() { _edit = new PayrollCommissionItemRule(); _itemId = null; }

	private void Edit(PayrollCommissionItemRule rule)
	{
		_itemId = rule.ItemId;
		_edit = new PayrollCommissionItemRule
		{
		Id = rule.Id, ItemId = rule.ItemId, Method = rule.Method,
		QuantityBasis = rule.QuantityBasis, ProfitPercent = rule.ProfitPercent,
		EmployeePercent = rule.EmployeePercent, UnitValue = rule.UnitValue,
			IsExcluded = rule.IsExcluded, IsActive = rule.IsActive
		};
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			_edit.ItemId = _itemId ?? Guid.Empty;
			await Commissions.SaveRuleAsync(_edit, Actor);
			await LoadAsync();
			New();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
