using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة قواعد العمولة داخل شاشة العمولات: قاعدة لكل صنف (0287) وقاعدة لكل
/// تصنيف (0290) بتاريخ سريان إلزامي ومعاينة أثر قبل الحفظ.
/// </summary>
public partial class CommissionRulesPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<ItemOption> Items { get; set; } =
		Array.Empty<ItemOption>();
	[Parameter] public IReadOnlyList<ItemCategory> Categories { get; set; } =
		Array.Empty<ItemCategory>();
	/// <summary>بنود المرتبات التي يمكن توجيه مبلغ القاعدة إليها (0299).</summary>
	[Parameter] public IReadOnlyList<PayrollItem> PayrollItems { get; set; } =
		Array.Empty<PayrollItem>();

	private IReadOnlyList<PayrollCommissionItemRule> _rules =
		Array.Empty<PayrollCommissionItemRule>();
	private IReadOnlyList<PayrollCommissionCategoryRule> _categoryRules =
		Array.Empty<PayrollCommissionCategoryRule>();
	private PayrollCommissionItemRule _edit = new();
	private PayrollCommissionCategoryRule _categoryEdit = new();
	private Guid? _itemId;
	private Guid? _categoryId;
	private string _scope = PayrollCommissionScopes.Item;
	private DateTime? _effectiveFrom = DateTime.Today;
	private PayrollCommissionCategoryImpact? _impact;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync()
	{
		_rules = await Commissions.ListRulesAsync();
		_categoryRules = await Commissions.ListCategoryRulesAsync();
	}

	private string MethodLabel(string method) => method switch
	{
		PayrollCommissionMethods.Quantity => T.T("payroll.commissions.method_quantity"),
		PayrollCommissionMethods.Both => T.T("payroll.commissions.method_both"),
		_ => T.T("payroll.commissions.method_revenue")
	};

	private static string CategoryLabel(ItemCategory category) =>
		category.ParentName is { Length: > 0 } parent
			? $"{category.Code} — {category.NameAr} ({parent})"
			: $"{category.Code} — {category.NameAr}";

	private void New()
	{
		_edit = new PayrollCommissionItemRule();
		_categoryEdit = new PayrollCommissionCategoryRule();
		_itemId = null;
		_categoryId = null;
		_impact = null;
	}

	private void Edit(PayrollCommissionItemRule rule)
	{
		_scope = PayrollCommissionScopes.Item;
		_itemId = rule.ItemId;
		_edit = new PayrollCommissionItemRule
		{
			Id = rule.Id, ItemId = rule.ItemId, Method = rule.Method,
			QuantityBasis = rule.QuantityBasis, ProfitPercent = rule.ProfitPercent,
			EmployeePercent = rule.EmployeePercent, UnitValue = rule.UnitValue,
			MaxPercentOfRevenue = rule.MaxPercentOfRevenue,
			PayrollItemId = rule.PayrollItemId,
			IsExcluded = rule.IsExcluded, IsActive = rule.IsActive
		};
	}

	private void EditCategory(PayrollCommissionCategoryRule rule)
	{
		_scope = PayrollCommissionScopes.Category;
		_categoryId = rule.CategoryId;
		_effectiveFrom = rule.EffectiveFrom.ToDateTime(TimeOnly.MinValue);
		_impact = null;
		_categoryEdit = new PayrollCommissionCategoryRule
		{
			Id = rule.Id, CategoryId = rule.CategoryId, Method = rule.Method,
			QuantityBasis = rule.QuantityBasis, ProfitPercent = rule.ProfitPercent,
			EmployeePercent = rule.EmployeePercent, UnitValue = rule.UnitValue,
			MaxPercentOfRevenue = rule.MaxPercentOfRevenue,
			PayrollItemId = rule.PayrollItemId,
			IsExcluded = rule.IsExcluded, IsActive = rule.IsActive,
			EffectiveFrom = rule.EffectiveFrom
		};
		// حقول النموذج الظاهرة مربوطة بـ_edit: تُملأ من القاعدة عند التعديل.
		_edit = PayrollCommissionRuleForm.FromCategoryRule(rule);
	}

	private async Task PreviewAsync()
	{
		if (Actor is null || _categoryId is null || _effectiveFrom is null) return;
		_busy = true;
		try
		{
			_impact = await Commissions.PreviewCategoryRuleAsync(_categoryId.Value,
				DateOnly.FromDateTime(_effectiveFrom.Value));
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			if (_scope == PayrollCommissionScopes.Category)
			{
				// القيم المدخلة في حقول النموذج (_edit) تُنقل لقاعدة التصنيف.
				PayrollCommissionRuleForm.ApplyToCategoryRule(_edit, _categoryEdit);
				_categoryEdit.CategoryId = _categoryId ?? Guid.Empty;
				_categoryEdit.EffectiveFrom = _effectiveFrom is null
					? default : DateOnly.FromDateTime(_effectiveFrom.Value);
				await Commissions.SaveCategoryRuleAsync(_categoryEdit, Actor);
			}
			else
			{
				_edit.ItemId = _itemId ?? Guid.Empty;
				await Commissions.SaveRuleAsync(_edit, Actor);
			}
			await LoadAsync();
			New();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
