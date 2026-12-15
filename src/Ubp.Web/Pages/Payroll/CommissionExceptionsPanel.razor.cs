using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة استثناءات نسب الموظفين على الأصناف (0287) وعلى التصنيفات كاملة
/// (0290): النسبة/قيمة الوحدة الخاصة تتغلب على القيم العامة للقاعدة الفائزة.
/// </summary>
public partial class CommissionExceptionsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<ItemOption> Items { get; set; } =
		Array.Empty<ItemOption>();
	[Parameter] public IReadOnlyList<ItemCategory> Categories { get; set; } =
		Array.Empty<ItemCategory>();
	[Parameter] public IReadOnlyList<Employee> Employees { get; set; } =
		Array.Empty<Employee>();
	/// <summary>بنود المرتبات التي يمكن توجيه استثناء التصنيف إليها (0302).</summary>
	[Parameter] public IReadOnlyList<PayrollItem> PayrollItems { get; set; } =
		Array.Empty<PayrollItem>();

	private IReadOnlyList<PayrollCommissionEmployeeException> _exceptions =
		Array.Empty<PayrollCommissionEmployeeException>();
	private IReadOnlyList<PayrollCommissionEmployeeCategoryException> _categoryExceptions =
		Array.Empty<PayrollCommissionEmployeeCategoryException>();
	private PayrollCommissionEmployeeException _edit = new();
	private PayrollCommissionEmployeeCategoryException _categoryEdit = new();
	private Guid? _employeeId;
	private Guid? _itemId;
	private Guid? _categoryId;
	private string _scope = PayrollCommissionScopes.Item;
	private decimal? _percent;
	private decimal? _unit;
	private decimal? _max;
	private Guid? _payrollItemId;
	private bool _isActive = true;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync()
	{
		_exceptions = await Commissions.ListExceptionsAsync();
		_categoryExceptions = await Commissions.ListCategoryExceptionsAsync();
	}

	private void New()
	{
		_edit = new PayrollCommissionEmployeeException();
		_categoryEdit = new PayrollCommissionEmployeeCategoryException();
		_employeeId = null;
		_itemId = null;
		_categoryId = null;
		_percent = null;
		_unit = null;
		_max = null;
		_payrollItemId = null;
		_isActive = true;
	}

	private void Edit(PayrollCommissionEmployeeException exception)
	{
		_scope = PayrollCommissionScopes.Item;
		_employeeId = exception.EmployeeId;
		_itemId = exception.ItemId;
		_percent = exception.EmployeePercent;
		_unit = exception.UnitValue;
		_max = exception.MaxPercentOfRevenue;
		_isActive = exception.IsActive;
		_edit = new PayrollCommissionEmployeeException
		{
			Id = exception.Id, EmployeeId = exception.EmployeeId,
			ItemId = exception.ItemId, EmployeePercent = exception.EmployeePercent,
			UnitValue = exception.UnitValue, MaxPercentOfRevenue = exception.MaxPercentOfRevenue,
			IsActive = exception.IsActive
		};
	}

	private void EditCategory(PayrollCommissionEmployeeCategoryException exception)
	{
		_scope = PayrollCommissionScopes.Category;
		_employeeId = exception.EmployeeId;
		_categoryId = exception.CategoryId;
		_percent = exception.EmployeePercent;
		_unit = exception.UnitValue;
		_max = exception.MaxPercentOfRevenue;
		_payrollItemId = exception.PayrollItemId;
		_isActive = exception.IsActive;
		_categoryEdit = new PayrollCommissionEmployeeCategoryException
		{
			Id = exception.Id, EmployeeId = exception.EmployeeId,
			CategoryId = exception.CategoryId, EmployeePercent = exception.EmployeePercent,
			UnitValue = exception.UnitValue, MaxPercentOfRevenue = exception.MaxPercentOfRevenue,
			PayrollItemId = exception.PayrollItemId,
			IsActive = exception.IsActive
		};
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			if (_scope == PayrollCommissionScopes.Category)
			{
				_categoryEdit.EmployeeId = _employeeId ?? Guid.Empty;
				_categoryEdit.CategoryId = _categoryId ?? Guid.Empty;
				_categoryEdit.EmployeePercent = _percent;
				_categoryEdit.UnitValue = _unit;
				_categoryEdit.MaxPercentOfRevenue = _max;
				_categoryEdit.PayrollItemId = _payrollItemId;
				_categoryEdit.IsActive = _isActive;
				await Commissions.SaveCategoryExceptionAsync(_categoryEdit, Actor);
			}
			else
			{
				_edit.EmployeeId = _employeeId ?? Guid.Empty;
				_edit.ItemId = _itemId ?? Guid.Empty;
				_edit.EmployeePercent = _percent;
				_edit.UnitValue = _unit;
				_edit.MaxPercentOfRevenue = _max;
				_edit.IsActive = _isActive;
				await Commissions.SaveExceptionAsync(_edit, Actor);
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
