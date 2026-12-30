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
	private Guid? _methodId;
	private string? _accountReference;
	private decimal? _amount;
	private decimal? _percentage;
	private DateTime? _effectiveFrom = DateTime.Today;
	private DateTime? _effectiveTo;
	private bool _busy;
	private IReadOnlyList<PayrollPaymentCategory> _categories =
		Array.Empty<PayrollPaymentCategory>();
	private Guid? _categoryId;
	private string? _newCategory;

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
			_categories = await Settings.ListCategoriesAsync(Actor);
			_categoryId = await Settings.GetEmployeeCategoryAsync(Actor, EmployeeId);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>اسم الطريقة — الخزينة بالمعرّف (0314)؛ والصف القديم بلا معرّف يُعلَّم
	/// «غير محددة» لأن كوده 'DEFAULT' مشترك بين الخزائن فلا يمكن تمييزه.</summary>
	private string MethodLabel(PayrollPaymentSetting row)
	{
		if (row.TreasuryMethodId is { } id)
			return _methods.FirstOrDefault(m => m.Id == id) is { } method
				? $"{method.NameAr} — {method.TreasuryName}"
				: row.PaymentMethodCode;
		return T.T("payroll.payment_settings.method_unspecified");
	}

	private void Edit(PayrollPaymentSetting row)
	{
		_editingId = row.Id;
		_methodId = row.TreasuryMethodId;
		_accountReference = row.AccountReference;
		_amount = row.Amount;
		_percentage = row.Percentage;
		_effectiveFrom = row.EffectiveFrom.ToDateTime(TimeOnly.MinValue);
		_effectiveTo = row.EffectiveTo?.ToDateTime(TimeOnly.MinValue);
	}

	private void ResetForm()
	{
		_editingId = null;
		_methodId = null;
		_accountReference = null;
		_amount = null;
		_percentage = null;
		_effectiveFrom = DateTime.Today;
		_effectiveTo = null;
	}

	private async Task SaveAsync()
	{
		if (Actor is null || _busy) return;
		if (_methodId is null || _effectiveFrom is null)
		{ Snackbar.Add(T.T("validation.required_fields"), Severity.Warning); return; }
		_busy = true;
		try
		{
			await Settings.SaveAsync(Actor, new PayrollPaymentSetting
			{
				Id = _editingId ?? Guid.Empty, EmployeeId = EmployeeId, TreasuryMethodId = _methodId,
				PaymentMethodCode = _methods.FirstOrDefault(m => m.Id == _methodId)?.Code ?? "",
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

	/// <summary>ربط الموظف بتصنيف صرف (0377) — فلترة فقط، طريقته المسجلة كما هي.</summary>
	private async Task CategoryChangedAsync(Guid? categoryId)
	{
		if (Actor is null) return;
		try
		{
			await Settings.SetEmployeeCategoryAsync(Actor, EmployeeId, categoryId);
			_categoryId = categoryId;
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task AddCategoryAsync()
	{
		if (Actor is null || _busy || string.IsNullOrWhiteSpace(_newCategory)) return;
		_busy = true;
		try
		{
			var id = await Settings.SaveCategoryAsync(Actor, _newCategory);
			_newCategory = null;
			await LoadAsync();
			await CategoryChangedAsync(id);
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
