using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>كود مكوّن Employees — مفصول عن الوسم (تقسيم سقف 300 سطر، لا تغيير سلوك).</summary>
public partial class Employees
{
	private IReadOnlyList<PayrollEmployeeProfileRow> _rows = Array.Empty<PayrollEmployeeProfileRow>();
	private IReadOnlyList<PayrollGroup> _groups = Array.Empty<PayrollGroup>();
	private IReadOnlyList<PayrollTaxTreatment> _treatments = Array.Empty<PayrollTaxTreatment>();
	private IReadOnlyList<PayrollInsuranceStatus> _statuses = Array.Empty<PayrollInsuranceStatus>();
	private IReadOnlyList<PayrollComprehensiveHealthStatus> _comprehensiveHealthStatuses = Array.Empty<PayrollComprehensiveHealthStatus>();
	private IReadOnlyList<string> _missing = Array.Empty<string>();
	private PayrollEmployeeProfileRow? _selected;
	private string _search = "";
	private string _status = "";
	private Guid? _groupId;
	private string? _nationalId, _passport, _insuranceNumber, _taxTreatment, _insuranceStatus, _comprehensiveHealthStatus, _nationality;
	private DateTime? _treatmentEffectiveFrom;
	private int? _workingHours;
	private int _dependents, _wives;
	private bool _salarySuspended, _timeManagement;
	private bool _subjectToTax = true, _subjectToInsurance = true, _subjectToHealth = true;
	private string? _hiddenNote;
	private bool _copyOpen, _copyClassification = true, _copyEmployment = true, _copyFamily, _copyIdentifiers, _copyContract = true;
	private bool _copyItems = true;
	private IReadOnlyList<PayrollEmployeeItem> _employeeItems = Array.Empty<PayrollEmployeeItem>();
	private IReadOnlyList<PayrollItemPolicy> _itemPolicies = Array.Empty<PayrollItemPolicy>();
	private IReadOnlyList<PayrollItem> _allItems = Array.Empty<PayrollItem>();
	private HashSet<Guid> _fixedMethodItemIds = new();
	private bool _copyCostCenters, _copyPaymentSettings, _copyOpeningBalances, _copyShiftAssignment;
	private string _copySourceId = "";
	private decimal? _copySalary;
	private DateTime? _copyContractFrom = DateTime.Today;
	private PayrollEmployeeCopyPlan? _copyPlan;
	private PayrollEmployeeCopyResult? _copyResult;
	protected override string ScreenCode => ScreenCodes.PayrollEmployees;

	protected override async Task OnLoadAsync()
	{
		// (0268) مفاتيح الخضوع: كل مفتاح مطفي يخفي بنوده من الملف.
		var appSettings = await CompanySettings.GetAsync();
		_subjectToTax = appSettings.SubjectToPayrollTax;
		_subjectToInsurance = appSettings.SubjectToSocialInsurance;
		_subjectToHealth = appSettings.SubjectToHealthInsurance;
		_hiddenNote = HiddenAreasNote();
		_groups = await PayrollConfiguration.ListGroupsAsync();
		_allItems = await PayrollConfiguration.ListItemsAsync(false);
		_itemPolicies = await PayrollConfiguration.ListItemPoliciesAsync();
		_treatments = await Statutory.ListTaxTreatmentsAsync();
		_statuses = await Statutory.ListInsuranceStatusesAsync();
		_comprehensiveHealthStatuses = await Statutory.ListComprehensiveHealthStatusesAsync();
		await LoadAsync();
	}

	private async Task LoadAsync()
	{
		try
		{
			_rows = await Profiles.ListAsync(string.IsNullOrWhiteSpace(_status) ? null : _status,
				string.IsNullOrWhiteSpace(_search) ? null : _search);
			if (_selected is not null)
				_selected = _rows.FirstOrDefault(x => x.EmployeeId == _selected.EmployeeId);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task SelectAsync(PayrollEmployeeProfileRow row)
	{
		_selected = row;
		_groupId = row.PayrollGroupId;
		_nationalId = row.NationalId;
		_passport = row.PassportNumber;
		_insuranceNumber = row.InsuranceNumber;
		_taxTreatment = row.TaxTreatmentCode;
		_treatmentEffectiveFrom = row.TaxTreatmentEffectiveFrom is { } effective
			? effective.ToDateTime(TimeOnly.MinValue) : null;
		_insuranceStatus = row.InsuranceStatusCode;
		_comprehensiveHealthStatus = row.ComprehensiveHealthStatusCode;
		_nationality = row.NationalityCode;
		_workingHours = row.WorkingHoursPerMonth;
		_dependents = row.Dependents;
		_wives = row.NonWorkingWives;
		_salarySuspended = row.SalarySuspended;
		_timeManagement = row.TimeManagementEnabled;
		_missing = PayrollEmployeeProfileService.MissingRequiredFields(row,
			Array.Empty<PayrollEmployeeFieldSetting>(), DateOnly.FromDateTime(DateTime.Today),
			_subjectToTax, _subjectToInsurance);
		// بنود المرتب (0270): صفوف ناقصة تُنشأ كسولة عند أول فتح للقسم.
		try
		{
			_employeeItems = await PayrollConfiguration.EnsureEmployeeItemsAsync(row.EmployeeId,
				Actor?.UserId);
			var today = DateOnly.FromDateTime(DateTime.Today);
			_fixedMethodItemIds = _allItems
				.Where(item =>
				{
					var policy = PayrollManualItems.EffectivePolicy(_itemPolicies, item.Id, today);
					return policy is null ||
						string.Equals(policy.Method, PayrollItemPolicyMethods.Fixed,
							StringComparison.OrdinalIgnoreCase);
				})
				.Select(item => item.Id)
				.ToHashSet();
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>حفظ تفعيل بنود المرتب وقيم خلاياها — قيمة سالبة مرفوضة إلا لبند يسمح بالسالب.</summary>
	private async Task SaveEmployeeItemsAsync()
	{
		if (_selected is null || Actor is null) return;
		foreach (var row in _employeeItems.Where(x => x.IsActive))
		{
			var item = _allItems.FirstOrDefault(x => x.Id == row.PayrollItemId);
			if (row.Amount < 0 && item is not { AllowNegative: true })
			{
				Snackbar.Add($"القيمة السالبة غير مسموحة للبند {row.ItemCode}.", Severity.Warning);
				return;
			}
		}
		try
		{
			await PayrollConfiguration.SaveEmployeeItemsAsync(_selected.EmployeeId,
				_employeeItems, Actor.UserId);
			Snackbar.Add(T.T("payroll.employee.items_saved"), Severity.Success);
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>سطر التنبيه أعلى الملف عند إخفاء أي مجموعة بنود بسبب مفتاح خضوع مطفي.</summary>
	private string? HiddenAreasNote()
	{
		var off = new List<string>();
		if (!_subjectToTax) off.Add(T.T("payroll.employees.hidden_area_tax"));
		if (!_subjectToInsurance) off.Add(T.T("payroll.employees.hidden_area_insurance"));
		if (!_subjectToHealth) off.Add(T.T("payroll.employees.hidden_area_health"));
		return off.Count == 0 ? null : T.T("payroll.employees.subject_hidden_note", string.Join("، ", off));
	}

	private async Task RegisterAsync()
	{
		if (_selected is null || Actor is null) return;
		try
		{
			await Profiles.RegisterAsync(_selected.EmployeeId, Actor);
			await LoadAsync();
			Snackbar.Add("تم التسجيل المبدئي للموظف.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task SaveAsync()
	{
		if (_selected is null || Actor is null) return;
		try
		{
			var saved = await Profiles.SaveAsync(_selected.EmployeeId, new PayrollEmployeeProfileInput
			{
				Status = PayrollEmployeeStatuses.Incomplete,
				PayrollGroupId = _groupId,
				NationalId = _nationalId, PassportNumber = _passport, InsuranceNumber = _insuranceNumber,
				TaxTreatmentCode = _taxTreatment,
				TaxTreatmentEffectiveFrom = _treatmentEffectiveFrom is null
					? null : DateOnly.FromDateTime(_treatmentEffectiveFrom.Value),
				InsuranceStatusCode = _insuranceStatus,
				ComprehensiveHealthStatusCode = _comprehensiveHealthStatus,
				NationalityCode = _nationality, WorkingHoursPerMonth = _workingHours,
				Dependents = Math.Max(0, _dependents), NonWorkingWives = Math.Max(0, _wives),
				SalarySuspended = _salarySuspended, TimeManagementEnabled = _timeManagement
			}, Actor);
			_selected = saved;
			await LoadAsync();
			Snackbar.Add("تم حفظ بيانات ملف المرتب.", Severity.Success);
			// (0269) تحذير ناعم فقط — لا يمنع الحفظ: نفس الرقم القومي على سجل
			// نشط آخر يعني أن التراكمي الضريبي مشترك بين السجلين.
			if (!string.IsNullOrWhiteSpace(_nationalId))
			{
				var dups = await Profiles.FindNationalIdDuplicatesAsync(_nationalId, saved.EmployeeId);
				if (dups.Count > 0)
					Snackbar.Add(T.T("payroll.employee.national_id_duplicate_warning",
						string.Join("، ", dups.Select(d => $"{d.Code} — {d.NameAr}"))),
						Severity.Warning);
			}
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task ApproveAsync()
	{
		if (_selected is null || Actor is null) return;
		try
		{
			_selected = await Profiles.ApproveAsync(_selected.EmployeeId, Actor);
			_missing = Array.Empty<string>();
			await LoadAsync();
			Snackbar.Add("تم اعتماد الموظف وأصبح جاهزاً لدورة المرتبات.", Severity.Success);
		}
		catch (AppException ex)
		{
			_missing = PayrollEmployeeProfileService.MissingRequiredFields(_selected,
				Array.Empty<PayrollEmployeeFieldSetting>(), DateOnly.FromDateTime(DateTime.Today),
				_subjectToTax, _subjectToInsurance);
			ShowError(ex);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task SetStatusAsync(string status)
	{
		if (_selected is null || Actor is null) return;
		try
		{
			await Profiles.SetStatusAsync(_selected.EmployeeId, status, Actor);
			await LoadAsync();
			Snackbar.Add("تم تحديث حالة الموظف.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private static string StatusLabel(string status) => status switch
	{
		PayrollEmployeeStatuses.Draft => "تسجيل مبدئي",
		PayrollEmployeeStatuses.Incomplete => "تحت استكمال البيانات",
		PayrollEmployeeStatuses.Approved => "معتمد وجاهز",
		PayrollEmployeeStatuses.Suspended => "موقوف مؤقتاً",
		PayrollEmployeeStatuses.Terminated => "منتهي الخدمة",
		_ => status
	};

	private static Color StatusColor(string status) => status switch
	{
		PayrollEmployeeStatuses.Approved => Color.Success,
		PayrollEmployeeStatuses.Incomplete => Color.Warning,
		PayrollEmployeeStatuses.Suspended => Color.Error,
		PayrollEmployeeStatuses.Terminated => Color.Dark,
		_ => Color.Default
	};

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
