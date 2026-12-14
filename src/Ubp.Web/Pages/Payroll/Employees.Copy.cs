using MudBlazor;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Payroll;

/// <summary>جزء من مكوّن Employees — نسخ ملف موظف (تقسيم سقف 300 سطر، لا تغيير سلوك).</summary>
public partial class Employees
{
	private void ToggleCopy()
	{
		_copyOpen = !_copyOpen;
		_copyPlan = null;
	}

	private PayrollEmployeeCopyOptions CopyOptions() => new()
	{
		// (0268) نسخ التصنيف الضريبي/التأميني مقفول عند إطفاء المفاتيح الثلاثة كلها
		// (خانته مخفاة في النافذة)، وإلا يُنسخ كما هو محدد.
		CopyClassification = _copyClassification && (_subjectToTax || _subjectToInsurance || _subjectToHealth),
		CopyEmploymentSettings = _copyEmployment,
		CopyFamilyData = _copyFamily,
		CopyPersonalIdentifiers = _copyIdentifiers,
		CopyContract = _copyContract,
		CopyPayrollItems = _copyItems,
		CopyCostCenters = _copyCostCenters,
		CopyPaymentSettings = _copyPaymentSettings,
		CopyOpeningBalances = _copyOpeningBalances,
		CopyShiftAssignment = _copyShiftAssignment,
		SalaryOverride = _copySalary,
		ContractEffectiveFrom = _copyContractFrom is null ? null : DateOnly.FromDateTime(_copyContractFrom.Value)
	};

	private bool TryCopyIds(out Guid sourceId, out Guid targetId)
	{
		(sourceId, targetId) = (Guid.Empty, Guid.Empty);
		if (_selected is null) return false;
		if (!Guid.TryParse(_copySourceId, out sourceId))
		{ Snackbar.Add("أدخل معرف الموظف المصدر صحيحاً.", Severity.Warning); return false; }
		targetId = _selected.EmployeeId;
		return true;
	}

	private async Task PreviewCopyAsync()
	{
		if (Actor is null || !TryCopyIds(out var sourceId, out var targetId)) return;
		try { _copyPlan = await CopyService.PlanAsync(sourceId, targetId, CopyOptions(), Actor); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); _copyPlan = null; }
	}

	private async Task ApplyCopyAsync()
	{
		if (Actor is null || !TryCopyIds(out var sourceId, out var targetId)) return;
		try
		{
			_copyResult = await CopyService.ApplyAsync(sourceId, targetId, CopyOptions(), Actor);
			_copyPlan = _copyResult.Plan;
			await LoadAsync();
			Snackbar.Add($"تم النسخ — ملف {_copyResult.CostCenters} مركز تكلفة، {_copyResult.PaymentSettings} إعداد صرف.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
