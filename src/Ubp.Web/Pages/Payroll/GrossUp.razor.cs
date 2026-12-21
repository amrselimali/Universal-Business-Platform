using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// كود شاشة Gross-up — مفصول عن الوسم. السياسة تُحفظ عبر
/// IPayrollStatutoryRepository.SaveGrossUpPolicyAsync، والحساب قراءة فقط عبر
/// PayrollGrossUpService (بلا كتابة وبلا استهلاك أرصدة).
/// </summary>
public partial class GrossUp
{
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<PayrollTaxTreatment> _treatments = Array.Empty<PayrollTaxTreatment>();
	private PayrollGrossUpPolicy? _policy;
	private PayrollGrossUpResult? _result;

	private bool _editing;
	private string _code = "";
	private string? _solver;
	private decimal? _tolerance;
	private int? _maxIterations;
	private bool _approved;

	private Guid? _employeeId;
	private decimal? _targetNet;
	private DateTime? _asOf = DateTime.Today;
	private string? _treatmentCode;
	private bool _busy;
	private bool _subjectToTax = true;

	protected override string ScreenCode => ScreenCodes.PayrollGrossUp;

	protected override async Task OnLoadAsync()
	{
		var s = await CompanySettings.GetAsync();
		_subjectToTax = s.SubjectToPayrollTax;
		_employees = await Employees.ListActiveOptionsAsync(Array.Empty<Guid>(), true,
			includeSeniorManagement: Actor?.CanViewSeniorManagement ?? false);
		_treatments = await Statutory.ListTaxTreatmentsAsync();
		await ReloadPolicyAsync();
	}

	private async Task ReloadPolicyAsync()
	{
		_policy = await Statutory.GetGrossUpPolicyAsync();
		if (_policy is null) ClearPolicyForm();
		else FillPolicyForm(_policy);
	}

	private void FillPolicyForm(PayrollGrossUpPolicy policy)
	{
		_editing = true;
		_code = policy.Code;
		_solver = policy.SolverCode;
		_tolerance = policy.Tolerance;
		_maxIterations = policy.MaxIterations;
		_approved = policy.IsApproved;
	}

	private void ClearPolicyForm()
	{
		_editing = false;
		_code = "";
		_solver = null;
		_tolerance = null;
		_maxIterations = null;
		_approved = false;
	}

	private async Task SavePolicyAsync()
	{
		if (string.IsNullOrWhiteSpace(_code))
		{ Snackbar.Add("أدخل كود السياسة.", Severity.Warning); return; }
		if (string.IsNullOrWhiteSpace(_solver))
		{ Snackbar.Add("اختر طريقة الحل.", Severity.Warning); return; }
		if (_tolerance is null or <= 0)
		{ Snackbar.Add("أدخل تفاوتاً مسموحاً أكبر من صفر.", Severity.Warning); return; }
		if (_maxIterations is null or <= 0)
		{ Snackbar.Add("أدخل أقصى عدد تكرارات أكبر من صفر.", Severity.Warning); return; }
		_busy = true;
		try
		{
			await Statutory.SaveGrossUpPolicyAsync(new PayrollGrossUpPolicy
			{
				Id = _policy?.Id ?? Guid.Empty,
				Code = _code.Trim(),
				SolverCode = _solver.Trim(),
				Tolerance = _tolerance.Value,
				MaxIterations = _maxIterations.Value,
				IsApproved = _approved
			});
			await ReloadPolicyAsync();
			Snackbar.Add("تم حفظ سياسة Gross-up.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task CalculateAsync()
	{
		if (_employeeId is not { } employeeId)
		{ Snackbar.Add("اختر موظفاً أولاً.", Severity.Warning); return; }
		if (_targetNet is null or <= 0)
		{ Snackbar.Add("أدخل صافياً مستهدفاً أكبر من صفر.", Severity.Warning); return; }
		if (_policy is null)
		{ Snackbar.Add("عرّف سياسة Gross-up واحفظها أولاً.", Severity.Warning); return; }
		_busy = true;
		try
		{
			_result = await GrossUpService.SolveAsync(new PayrollGrossUpRequest
			{
				EmployeeId = employeeId,
				TargetNet = _targetNet.Value,
				AsOfDate = _asOf is null ? default : DateOnly.FromDateTime(_asOf.Value),
				TaxTreatmentCodeOverride = string.IsNullOrWhiteSpace(_treatmentCode)
					? null
					: _treatmentCode.Trim()
			}, actor: Actor);
			if (!_result.Solution.Converged)
				Snackbar.Add($"لم يتقارب الحل ({_result.Solution.Reason}).", Severity.Warning);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
