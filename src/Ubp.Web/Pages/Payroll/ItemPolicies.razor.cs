using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>كود مكوّن ItemPolicies — سياسات حساب بنود المرتبات (0270).</summary>
public partial class ItemPolicies
{
	private IReadOnlyList<PayrollItem> _items = Array.Empty<PayrollItem>();
	private IReadOnlyList<PayrollFormula> _formulas = Array.Empty<PayrollFormula>();
	private IReadOnlyList<PayrollItemPolicy> _policies = Array.Empty<PayrollItemPolicy>();
	private Guid? _selectedItemId;
	private bool _editing;
	private Guid _editingId = Guid.Empty;
	private string _method = PayrollItemPolicyMethods.Fixed;
	private decimal? _percent;
	private string _base = PayrollItemPolicyBases.ContractGross;
	private string? _formulaCode;
	private decimal? _multiplier;
	private decimal? _hoursPerDay;
	private string _prorationMethod = PayrollProrationMethods.Calendar;
	private string? _weekendDays;
	private bool _absenceEnabled = true;
	private string _absenceBasis = PayrollAttendanceBases.Gross;
	private bool _missingDayAsAbsence;
	private bool _onlyTimeManaged;
	private bool _excludeWeekends;
	private bool _excludeApprovedLeaves;
	private DateTime? _effectiveFrom = DateTime.Today;
	private DateTime? _effectiveTo;
	private bool _isActive = true;
	protected override string ScreenCode => ScreenCodes.PayrollItemPolicies;

	protected override async Task OnLoadAsync()
	{
		// سياسات يدوية تُنشأ فقط لغير بنود السلف/الجزاءات (نظامية بلا سياسة).
		_items = (await PayrollConfiguration.ListItemsAsync(true))
			.Where(x => !string.Equals(x.Code, PayrollSystemItemCodes.LoanDeduction,
					StringComparison.OrdinalIgnoreCase) &&
				!string.Equals(x.Code, PayrollSystemItemCodes.PenaltyDeduction,
					StringComparison.OrdinalIgnoreCase))
			.ToList();
		_formulas = await PayrollConfiguration.ListFormulasAsync();
	}

	private async Task OnItemSelected(Guid? itemId)
	{
		_selectedItemId = itemId;
		_editing = false;
		await LoadPoliciesAsync();
	}

	private async Task LoadPoliciesAsync()
	{
		if (_selectedItemId is null) { _policies = Array.Empty<PayrollItemPolicy>(); return; }
		_policies = await PayrollConfiguration.ListItemPoliciesAsync(_selectedItemId);
	}

	/// <summary>الطرق المسموحة لبند: الإضافي/الغياب لهما طريقتهما فقط، وغيرهما ثابت/نسبة/معادلة.</summary>
	private IReadOnlyList<string> AllowedMethodsFor(PayrollItem item)
	{
		if (string.Equals(item.Code, PayrollSystemItemCodes.Overtime, StringComparison.OrdinalIgnoreCase))
			return new[] { PayrollItemPolicyMethods.Overtime };
		if (string.Equals(item.Code, PayrollSystemItemCodes.AbsenceDeduction, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(item.Code, PayrollSystemItemCodes.LateDeduction, StringComparison.OrdinalIgnoreCase))
			return new[] { PayrollItemPolicyMethods.Absence };
		return new[]
		{
			PayrollItemPolicyMethods.Fixed, PayrollItemPolicyMethods.Percentage,
			PayrollItemPolicyMethods.Formula
		};
	}

	/// <summary>(0295) سياسة بند خصم التأخير تستخدم طريقة الغياب نفسها، والمفتاح هنا للتأخير.</summary>
	private bool IsLateItem => _items.FirstOrDefault(x => x.Id == _selectedItemId) is { } item &&
		string.Equals(item.Code, PayrollSystemItemCodes.LateDeduction, StringComparison.OrdinalIgnoreCase);

	private IReadOnlyList<string> AllowedMethods(Guid itemId)
	{
		var item = _items.FirstOrDefault(x => x.Id == itemId);
		return item is null ? Array.Empty<string>() : AllowedMethodsFor(item);
	}

	private string MethodLabel(string method) => method switch
	{
		PayrollItemPolicyMethods.Fixed => T.T("payroll.policy.method_fixed"),
		PayrollItemPolicyMethods.Percentage => T.T("payroll.policy.method_percentage"),
		PayrollItemPolicyMethods.Formula => T.T("payroll.policy.method_formula"),
		PayrollItemPolicyMethods.Overtime => T.T("payroll.policy.method_overtime"),
		PayrollItemPolicyMethods.Absence => T.T("payroll.policy.method_absence"),
		_ => method
	};

	private string Summary(PayrollItemPolicy policy)
	{
		var p = PayrollItemPolicyParams.Parse(policy.Parameters);
		return policy.Method switch
		{
			PayrollItemPolicyMethods.Percentage =>
				$"{p.Percent?.ToString("0.##")}% — {(string.Equals(p.Base, PayrollItemPolicyBases.Insurable, StringComparison.OrdinalIgnoreCase) ? T.T("payroll.policy.base_insurable") : T.T("payroll.policy.base_contract_gross"))}",
			PayrollItemPolicyMethods.Formula => policy.FormulaCode ?? "—",
			PayrollItemPolicyMethods.Overtime =>
				$"×{p.OvertimeMultiplier?.ToString("0.##") ?? "—"} · {p.HoursPerDay?.ToString("0.##") ?? "—"} " +
				T.T("payroll.policy.hours_per_day"),
			PayrollItemPolicyMethods.Absence =>
				$"{(p.AbsenceEnabled == true ? "✓" : "✗")} — {p.AbsenceBasis ?? "—"}" +
				(policy.MissingDayAsAbsence ? $" · {T.T("payroll.policy.missing_day_short")}" : ""),
			_ => "—"
		};
	}

	private void NewPolicy()
	{
		if (_selectedItemId is null) return;
		_editingId = Guid.Empty;
		_method = AllowedMethods(_selectedItemId.Value).FirstOrDefault()
			?? PayrollItemPolicyMethods.Fixed;
		_percent = null;
		_base = PayrollItemPolicyBases.ContractGross;
		_formulaCode = null;
		_multiplier = null;
		_hoursPerDay = null;
		_prorationMethod = PayrollProrationMethods.Calendar;
		_weekendDays = null;
		_absenceEnabled = true;
		_absenceBasis = PayrollAttendanceBases.Gross;
		_missingDayAsAbsence = false;
		_onlyTimeManaged = false;
		_excludeWeekends = false;
		_excludeApprovedLeaves = false;
		_effectiveFrom = DateTime.Today;
		_effectiveTo = null;
		_isActive = true;
		_editing = true;
	}

	private void EditPolicy(PayrollItemPolicy policy)
	{
		_editingId = policy.Id;
		_method = policy.Method;
		var p = PayrollItemPolicyParams.Parse(policy.Parameters);
		_percent = p.Percent;
		_base = p.Base ?? PayrollItemPolicyBases.ContractGross;
		_formulaCode = policy.FormulaCode;
		_multiplier = p.OvertimeMultiplier;
		_hoursPerDay = p.HoursPerDay;
		_prorationMethod = p.ProrationMethod ?? PayrollProrationMethods.Calendar;
		_weekendDays = p.WeekendDays;
		_absenceEnabled = p.AbsenceEnabled ?? true;
		_absenceBasis = p.AbsenceBasis ?? PayrollAttendanceBases.Gross;
		_missingDayAsAbsence = policy.MissingDayAsAbsence;
		_onlyTimeManaged = policy.OnlyTimeManaged;
		_excludeWeekends = policy.ExcludeWeekends;
		_excludeApprovedLeaves = policy.ExcludeApprovedLeaves;
		_effectiveFrom = policy.EffectiveFrom.ToDateTime(TimeOnly.MinValue);
		_effectiveTo = policy.EffectiveTo?.ToDateTime(TimeOnly.MinValue);
		_isActive = policy.IsActive;
		_editing = true;
	}

	private void CancelEdit() => _editing = false;

	private async Task ToggleActiveAsync(PayrollItemPolicy policy)
	{
		if (Actor is null) return;
		try
		{
			await PolicyService.SetActiveAsync(policy.Id, !policy.IsActive, Actor);
			await LoadPoliciesAsync();
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private string BuildParameters()
	{
		return _method switch
		{
			PayrollItemPolicyMethods.Percentage =>
				PayrollItemPolicyParams.ToJson(_percent, _base),
			PayrollItemPolicyMethods.Overtime => PayrollItemPolicyParams.ToJson(
				new PayrollAttendanceSettings
				{
					OvertimeMultiplier = _multiplier ?? 1m,
					HoursPerDay = _hoursPerDay ?? 0m,
					ProrationMethod = _prorationMethod,
					WeekendDays = _weekendDays
				}, includeAbsence: false),
			PayrollItemPolicyMethods.Absence => PayrollItemPolicyParams.ToJson(
				new PayrollAttendanceSettings
				{
					AbsenceDeductionEnabled = _absenceEnabled,
					AbsenceBasis = _absenceBasis,
					HoursPerDay = _hoursPerDay ?? 0m,
					ProrationMethod = _prorationMethod,
					WeekendDays = _weekendDays
				}, includeAbsence: true),
			_ => "{}"
		};
	}

	private async Task SaveAsync()
	{
		if (Actor is null || _selectedItemId is null || _effectiveFrom is null)
		{
			Snackbar.Add("حدد البند وتاريخ السريان.", Severity.Warning);
			return;
		}
		try
		{
			await PolicyService.SaveAsync(new PayrollItemPolicy
			{
				Id = _editingId,
				PayrollItemId = _selectedItemId.Value,
				Method = _method,
				Parameters = BuildParameters(),
				FormulaCode = _method == PayrollItemPolicyMethods.Formula ? _formulaCode : null,
				EffectiveFrom = DateOnly.FromDateTime(_effectiveFrom.Value),
				EffectiveTo = _effectiveTo is null ? null : DateOnly.FromDateTime(_effectiveTo.Value),
				IsActive = _isActive,
				MissingDayAsAbsence = _missingDayAsAbsence,
				OnlyTimeManaged = _onlyTimeManaged,
				ExcludeWeekends = _excludeWeekends,
				ExcludeApprovedLeaves = _excludeApprovedLeaves
			}, Actor);
			_editing = false;
			await LoadPoliciesAsync();
			Snackbar.Add(T.T("payroll.policy.saved"), Severity.Success);
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
