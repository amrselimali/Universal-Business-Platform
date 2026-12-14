using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة صرف مصروفات الموظفين وأجر الجلسة داخل شاشة السلف والجزاءات
/// (0287): نوع الصرف معرّف من شاشة العمولات، والصرف قيد مصروف/خزينة
/// فوري بلا خصم مرتب. المبلغ يدخل مباشرة أو عدد جلسات × أجر الجلسة.
/// </summary>
public partial class EmployeeExpensePanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanCreate { get; set; }

	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<PayrollEmployeeExpenseType> _types =
		Array.Empty<PayrollEmployeeExpenseType>();
	private IReadOnlyList<Ubp.Core.Models.Treasury> _treasuries =
		Array.Empty<Ubp.Core.Models.Treasury>();
	private IReadOnlyList<PayrollEmployeeExpense> _rows =
		Array.Empty<PayrollEmployeeExpense>();
	private Guid? _branchId;
	private Guid? _employeeId;
	private Guid? _typeId;
	private Guid? _treasuryId;
	private DateTime? _docDate = DateTime.Today;
	private decimal? _sessionsCount;
	private decimal? _unitAmount;
	private decimal _amount;
	private bool _busy;

	protected override async Task OnInitializedAsync()
	{
		if (Actor is null) return;
		_branches = await Branching.OptionsAsync(Actor);
		_branchId = Actor.CurrentBranchId ?? _branches.FirstOrDefault()?.Id;
		_types = await Expenses.ListTypesAsync();
		await LoadBranchLookupsAsync();
		await LoadRowsAsync();
	}

	private async Task OnBranchChanged(Guid? branchId)
	{
		_branchId = branchId;
		_employeeId = null;
		_treasuryId = null;
		await LoadBranchLookupsAsync();
		await LoadRowsAsync();
	}

	private async Task LoadBranchLookupsAsync()
	{
		if (Actor is null) return;
		_employees = await MasterData.EmployeeBranchOptionsAsync(Actor, _branchId);
		_treasuries = await Lookup.TreasuriesAsync(Actor, _branchId);
	}

	private async Task LoadRowsAsync()
	{
		if (Actor is null) return;
		try { _rows = await Expenses.ListAsync(Actor, _branchId, null, null, null); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task DisburseAsync()
	{
		if (Actor is null || _branchId is null || _employeeId is null
			|| _typeId is null || _treasuryId is null || _docDate is null)
		{
			Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
			return;
		}
		_busy = true;
		try
		{
			var expense = await Expenses.CreateAsync(Actor, new PayrollEmployeeExpenseInput
			{
				BranchId = _branchId.Value,
				DocDate = DateOnly.FromDateTime(_docDate.Value),
				EmployeeId = _employeeId.Value, ExpenseTypeId = _typeId.Value,
				TreasuryId = _treasuryId.Value, SessionsCount = _sessionsCount,
				UnitAmount = _unitAmount, Amount = _amount
			});
			await LoadRowsAsync();
			Snackbar.Add(T.T("payroll.commissions.disbursed", expense.DocNo ?? ""),
				Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
