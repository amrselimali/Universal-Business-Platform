using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة قواعد فحص/بوابة لمرحلة واحدة داخل شاشة الفحوصات والمخرجات (0288).</summary>
public partial class CheckRulesPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public string Phase { get; set; } = PayrollCheckPhases.PreApproval;
	[Parameter] public string TitleKey { get; set; } = "payroll.validation.checks";
	/// <summary>تصنيفات الأصناف لضبط فحص الكمية المنفذة (0307).</summary>
	[Parameter] public IReadOnlyList<ItemCategory> Categories { get; set; } =
		Array.Empty<ItemCategory>();

	private IReadOnlyList<PayrollCheckRule> _rules = Array.Empty<PayrollCheckRule>();
	private bool _busy;
	/// <summary>إظهار أعمدة الحدود الدقيقة ونطاق التطبيق (مطوية افتراضياً — عرض فقط).</summary>
	private bool _showAdvanced;

	protected override async Task OnInitializedAsync()
	{
		// ترتيب العرض ترتيب تعريف الفحوصات لا أبجدية الكود.
		var order = Phase == PayrollCheckPhases.PreCalculation
			? PayrollCheckCodes.Gates : PayrollCheckCodes.PreApprovalChecks;
		_rules = (await Validation.ListRulesAsync())
			.Where(r => r.Phase == Phase)
			.OrderBy(r => Array.IndexOf(order, r.CheckCode))
			.ToList();
	}

	/// <summary>اسم التصنيف المختار في الخانة نفسها — لا معرّف داخلي أبداً.</summary>
	private string CategoryLabel(Guid? categoryId)
	{
		var category = Categories.FirstOrDefault(c => c.Id == categoryId);
		if (category is null) return "";
		return T.IsRtl ? category.NameAr : category.NameEn ?? category.NameAr;
	}

	private async Task SaveAsync(PayrollCheckRule rule)
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Validation.SaveRuleAsync(rule, Actor);
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
