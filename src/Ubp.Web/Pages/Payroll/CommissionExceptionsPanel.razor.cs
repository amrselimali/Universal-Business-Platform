using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة استثناءات نسب الموظفين على الأصناف (0287): النسبة/قيمة الوحدة
/// الخاصة تتغلب على قاعدة الصنف العامة عند حساب عمولة ذلك الموظف.
/// </summary>
public partial class CommissionExceptionsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<ItemOption> Items { get; set; } =
		Array.Empty<ItemOption>();
	[Parameter] public IReadOnlyList<Employee> Employees { get; set; } =
		Array.Empty<Employee>();

	private IReadOnlyList<PayrollCommissionEmployeeException> _exceptions =
		Array.Empty<PayrollCommissionEmployeeException>();
	private PayrollCommissionEmployeeException _edit = new();
	private Guid? _employeeId;
	private Guid? _itemId;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync() =>
		_exceptions = await Commissions.ListExceptionsAsync();

	private void New()
	{
		_edit = new PayrollCommissionEmployeeException();
		_employeeId = null;
		_itemId = null;
	}

	private void Edit(PayrollCommissionEmployeeException exception)
	{
		_employeeId = exception.EmployeeId;
		_itemId = exception.ItemId;
		_edit = new PayrollCommissionEmployeeException
		{
			Id = exception.Id, EmployeeId = exception.EmployeeId,
			ItemId = exception.ItemId, EmployeePercent = exception.EmployeePercent,
			UnitValue = exception.UnitValue, IsActive = exception.IsActive
		};
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			_edit.EmployeeId = _employeeId ?? Guid.Empty;
			_edit.ItemId = _itemId ?? Guid.Empty;
			await Commissions.SaveExceptionAsync(_edit, Actor);
			await LoadAsync();
			New();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
