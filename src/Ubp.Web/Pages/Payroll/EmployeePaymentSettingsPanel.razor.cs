using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Application.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// إعدادات سداد الموظف داخل ملف الموظف (0309): عرض وإضافة وتعديل وحذف سطور
/// employee_payment_settings — طريقة من طرق فرع الموظف، رقم حساب/محفظة،
/// مبلغ أو نسبة (أحدهما فقط)، وسريان من/إلى. الصلاحية: تعديل البيانات الحساسة.
/// </summary>
public partial class EmployeePaymentSettingsPanel
{
	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public Guid EmployeeId { get; set; }
	[Parameter] public Guid? BranchId { get; set; }
	[Parameter] public bool CanEdit { get; set; }

	private IReadOnlyList<PayrollPaymentSetting> _rows = Array.Empty<PayrollPaymentSetting>();
	private IReadOnlyList<TreasuryMethod> _methods = Array.Empty<TreasuryMethod>();
	private Guid _loadedEmployeeId;
	private Guid? _editingId;
	private string _methodCode = "";
	private string? _accountReference;
	private decimal? _amount;
	private decimal? _percentage;
	private DateTime? _effectiveFrom = DateTime.Today;
	private DateTime? _effectiveTo;
	private bool _busy;

	protected override async Task OnParametersSetAsync()
	{
		if (!CanEdit || _loadedEmployeeId == EmployeeId) return;
		_loadedEmployeeId = EmployeeId;
		await LoadAsync();
	}

	private async Task LoadAsync()
	{
		if (Actor is null) return;
		try
		{
			_rows = await Settings.ListAsync(Actor, EmployeeId);
			_methods = BranchId is { } branchId
				? await Settings.ListMethodsAsync(Actor, branchId)
				: Array.Empty<TreasuryMethod>();
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private string MethodLabel(string code) =>
		_methods.FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase))
			is { } method ? $"{method.NameAr} — {method.TreasuryName}" : code;

	private void Edit(PayrollPaymentSetting row)
	{
		_editingId = row.Id;
		_methodCode = row.PaymentMethodCode;
		_accountReference = row.AccountReference;
		_amount = row.Amount;
		_percentage = row.Percentage;
		_effectiveFrom = row.EffectiveFrom.ToDateTime(TimeOnly.MinValue);
		_effectiveTo = row.EffectiveTo?.ToDateTime(TimeOnly.MinValue);
	}

	private void ResetForm()
	{
		_editingId = null;
		_methodCode = "";
		_accountReference = null;
		_amount = null;
		_percentage = null;
		_effectiveFrom = DateTime.Today;
		_effectiveTo = null;
	}

	private async Task SaveAsync()
	{
		if (Actor is null || _busy) return;
		if (string.IsNullOrWhiteSpace(_methodCode) || _effectiveFrom is null)
		{ Snackbar.Add(T.T("validation.required_fields"), Severity.Warning); return; }
		_busy = true;
		try
		{
			await Settings.SaveAsync(Actor, new PayrollPaymentSetting
			{
				Id = _editingId ?? Guid.Empty, EmployeeId = EmployeeId, PaymentMethodCode = _methodCode,
				AccountReference = _accountReference, Amount = _amount, Percentage = _percentage,
				EffectiveFrom = DateOnly.FromDateTime(_effectiveFrom.Value),
				EffectiveTo = _effectiveTo is { } to ? DateOnly.FromDateTime(to) : null
			});
			ResetForm();
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task DeleteAsync(PayrollPaymentSetting row)
	{
		if (Actor is null) return;
		try
		{
			await Settings.DeleteAsync(Actor, row.Id);
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
