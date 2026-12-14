using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>لوحة تعريف أنواع صرف الموظف (أجر الجلسة وغيره) — 0287.</summary>
public partial class EmployeeExpenseTypesPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<Account> Accounts { get; set; } =
		Array.Empty<Account>();

	private IReadOnlyList<PayrollEmployeeExpenseType> _types =
		Array.Empty<PayrollEmployeeExpenseType>();
	private PayrollEmployeeExpenseType _edit = new();
	private Guid? _accountId;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync() =>
		_types = await Commissions.ListExpenseTypesAsync(false);

	private void New()
	{
		_edit = new PayrollEmployeeExpenseType();
		_accountId = null;
	}

	private void Edit(PayrollEmployeeExpenseType type)
	{
		_accountId = type.AccountId;
		_edit = new PayrollEmployeeExpenseType
		{
			Id = type.Id, Code = type.Code, NameAr = type.NameAr, NameEn = type.NameEn,
			AccountId = type.AccountId, IsSessionFee = type.IsSessionFee,
			IsActive = type.IsActive
		};
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			_edit.AccountId = _accountId ?? Guid.Empty;
			await Commissions.SaveExpenseTypeAsync(_edit, Actor);
			await LoadAsync();
			New();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
