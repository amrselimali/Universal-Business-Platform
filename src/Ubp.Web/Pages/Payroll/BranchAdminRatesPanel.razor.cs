using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة نسب الإدارة على تحصيل الفرع (0291): سطر لكل (موظف، فرع) بنسبة مستقلة،
/// بلا حد لعدد المديرين، مع إضافة وحذف وتعطيل وتحذير مجموع النسب فوق 100.
/// </summary>
public partial class BranchAdminRatesPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public IReadOnlyList<Employee> Employees { get; set; } =
		Array.Empty<Employee>();
	[Parameter] public IReadOnlyList<Branch> Branches { get; set; } =
		Array.Empty<Branch>();

	private IReadOnlyList<PayrollBranchAdminRate> _rates =
		Array.Empty<PayrollBranchAdminRate>();
	private IReadOnlyList<PayrollBranchAdminRateSummary> _summaries =
		Array.Empty<PayrollBranchAdminRateSummary>();
	private Guid? _employeeId;
	private Guid? _branchId;
	private decimal _percent;
	private bool _isActive = true;
	private DateTime? _effectiveFrom;
	private bool _busy;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync()
	{
		_rates = await Commissions.ListBranchAdminRatesAsync();
		_summaries = await Commissions.BranchAdminRateSummariesAsync();
	}

	private string BranchName(Guid branchId) =>
		Branches.FirstOrDefault(x => x.Id == branchId)?.NameAr ?? "—";

	private void New()
	{
		_employeeId = null;
		_branchId = null;
		_percent = 0m;
		_isActive = true;
		_effectiveFrom = null;
	}

	private void Edit(PayrollBranchAdminRate rate)
	{
		_employeeId = rate.EmployeeId;
		_branchId = rate.BranchId;
		_percent = rate.Percent;
		_isActive = rate.IsActive;
		_effectiveFrom = rate.EffectiveFrom?.ToDateTime(TimeOnly.MinValue);
	}

	private async Task SaveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			var rate = new PayrollBranchAdminRate
			{
				EmployeeId = _employeeId ?? Guid.Empty,
				BranchId = _branchId ?? Guid.Empty,
				Percent = _percent,
				IsActive = _isActive,
				EffectiveFrom = _effectiveFrom is null
					? null : DateOnly.FromDateTime(_effectiveFrom.Value)
			};
			await Commissions.SaveBranchAdminRateAsync(rate, Actor);
			await LoadAsync();
			New();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task DeleteAsync(PayrollBranchAdminRate rate)
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Commissions.DeleteBranchAdminRateAsync(rate.Id, Actor);
			await LoadAsync();
			Snackbar.Add(T.T("common.deleted"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
