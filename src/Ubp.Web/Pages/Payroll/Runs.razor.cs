using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>كود شاشة دورات المرتبات — مفصول عن الوسم لتقسيم السقف (لا تغيير سلوك).</summary>
public partial class Runs
{
	private string _salaryFrom = DateTime.Today.ToString("yyyy-MM-dd");
	private string _salaryTo = DateTime.Today.ToString("yyyy-MM-dd");
	private string _variablesFrom = DateTime.Today.ToString("yyyy-MM-dd");
	private string _variablesTo = DateTime.Today.ToString("yyyy-MM-dd");
	private DateTime? _cutoff;
	private Guid? _branchId;
	private Guid? _groupId;
	private DateTime? _expectedPaymentDate;
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private IReadOnlyList<PayrollGroup> _groups = Array.Empty<PayrollGroup>();
	private PayrollRun? _createdRun;
	private bool _creatingAdjustment;
	private IReadOnlyList<PayrollRun> _runs = Array.Empty<PayrollRun>();
	/// <summary>دورات لها قيود دفع مسودة معلّقة (المشكلة 8): حالة Paid تعني أن
	/// النقد سُجِّل في الدفعات، وهذا المؤشر يبيّن أن ترحيل قيود الدفع نفسه ما
	/// زال بانتظار اعتماد مراجعة الشفت.</summary>
	private HashSet<Guid> _runsWithDraftPayments = new();
	private IReadOnlyList<PayrollResult> _results = Array.Empty<PayrollResult>();
	private PayrollRegisterHiddenTotals? _hiddenTotals;
	private PayrollRun? _selectedRun;
	/// <summary>تاريخ قيد الاستحقاق المجمّع القابل للتعديل قبل الترحيل (0309).</summary>
	private DateTime? _accrualDate;
	/// <summary>سبب التجاوز المكتوب قبل تعليم أي ملاحظة متجاوزة (0311).</summary>
	private string? _overrideReason;
	private IReadOnlyList<PayrollPayment> _payments = Array.Empty<PayrollPayment>();
	private IReadOnlyList<PayrollRunIssue> _issues = Array.Empty<PayrollRunIssue>();
	/// <summary>تنبيهات «تنبيهاتي» المفعّلة الظاهرة للدورة المختارة بفروعها (0364).</summary>
	private IReadOnlyList<PayrollCalculationAlert> _alerts = Array.Empty<PayrollCalculationAlert>();
	private PayrollRunEmployeeStats? _stats;
	private IReadOnlyList<PayrollRunEmployeeState> _runEmployees = Array.Empty<PayrollRunEmployeeState>();
	private bool _calculating;
	private bool _periodDefaultEnabled;
	private int _periodStartDay = 1;
	private int _periodEndDay = 31;

	protected override string ScreenCode => ScreenCodes.PayrollRuns;

	// قائمة الدورات ضمن نطاق فروع المستخدم (0288) — كتقارير المرتبات.
	private Task<IReadOnlyList<PayrollRun>> ListRunsAsync() =>
		Actor is null ? PayrollRuns.ListAsync() : PayrollRuns.ListAsync(Actor);

	protected override async Task OnLoadAsync()
	{
		_runs = await ListRunsAsync();
		await RefreshDraftPaymentFlagsAsync();
		if (Actor is not null)
			_branches = await Branching.OptionsAsync(Actor);
		_groups = await PayrollConfiguration.ListGroupsAsync();
		// افتراضي فترة المرتب المفعَّل يملأ تواريخ الإنشاء (مرتب ومتغيرات).
		var defaults = await AttendanceQueries.GetPeriodDefaultsAsync();
		_periodDefaultEnabled = defaults.IsEnabled;
		_periodStartDay = defaults.StartDay;
		_periodEndDay = defaults.EndDay;
		if (defaults.IsEnabled) ApplyPeriodDefaults(defaults);
	}

	private void ApplyPeriodDefaults(PayrollPeriodDefaults defaults)
	{
		var (from, to) = defaults.Resolve(DateOnly.FromDateTime(DateTime.Today));
		_salaryFrom = from.ToString("yyyy-MM-dd");
		_salaryTo = to.ToString("yyyy-MM-dd");
		_variablesFrom = _salaryFrom;
		_variablesTo = _salaryTo;
	}

	private async Task SavePeriodDefaultsAsync()
	{
		var defaults = new PayrollPeriodDefaults
		{
			IsEnabled = _periodDefaultEnabled,
			StartDay = Math.Clamp(_periodStartDay, 1, 31),
			EndDay = Math.Clamp(_periodEndDay, 1, 31)
		};
		try
		{
			await AttendanceQueries.SavePeriodDefaultsAsync(defaults, Actor?.UserId);
			if (defaults.IsEnabled) ApplyPeriodDefaults(defaults);
			Snackbar.Add("تم حفظ افتراضي فترة المرتب.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>تحديث مؤشر قيود الدفع المسودة للدورات المعروضة (المشكلة 8) —
	/// استعلام واحد مجمّع للدورات كلها بدل استعلام لكل دورة.</summary>
	private async Task RefreshDraftPaymentFlagsAsync()
	{
		_runsWithDraftPayments = _runs.Count == 0
			? new HashSet<Guid>()
			: (await PayrollPaymentPosting.ListRunsWithPendingDraftPaymentsAsync(
				_runs.Select(r => r.Id))).ToHashSet();
	}

	private async Task CreateAsync()
	{
		if (!DateOnly.TryParse(_salaryFrom, out var salaryFrom) ||
			!DateOnly.TryParse(_salaryTo, out var salaryTo) ||
			!DateOnly.TryParse(_variablesFrom, out var variablesFrom) ||
			!DateOnly.TryParse(_variablesTo, out var variablesTo))
		{
			Snackbar.Add("أدخل التواريخ بصيغة yyyy-MM-dd.", Severity.Error);
			return;
		}
		if (_branchId is null)
		{
			Snackbar.Add(T.T("validation.payroll_run_branch_required"), Severity.Error);
			return;
		}

		try
		{
			_createdRun = new PayrollRun
			{
				Id = Guid.NewGuid(),
				BranchId = _branchId,
				GroupId = _groupId,
				ExpectedPaymentDate = _expectedPaymentDate is null
					? null : DateOnly.FromDateTime(_expectedPaymentDate.Value),
				SalaryFrom = salaryFrom,
				SalaryTo = salaryTo,
				VariablesFrom = variablesFrom,
				VariablesTo = variablesTo,
				CutoffAt = _cutoff?.ToUniversalTime()
			};
			await PayrollRuns.CreateAsync(_createdRun, Actor);
			_runs = await ListRunsAsync();
			Snackbar.Add("تم إنشاء دورة المرتبات.", Severity.Success);
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
			_createdRun = null;
		}
	}

	private async Task CreateAdjustmentAsync()
	{
		if (_creatingAdjustment) return;
		if (!DateOnly.TryParse(_variablesFrom, out var variablesFrom) ||
			!DateOnly.TryParse(_variablesTo, out var variablesTo))
		{
			Snackbar.Add("أدخل فترة المتغيرات بصيغة yyyy-MM-dd.", Severity.Error);
			return;
		}

		_creatingAdjustment = true;
		try
		{
			if (_branchId is null)
			{
				Snackbar.Add(T.T("validation.payroll_run_branch_required"), Severity.Error);
				return;
			}
			var run = new PayrollRun
			{
				Id = Guid.NewGuid(), RunType = PayrollRunTypes.Adjustment,
				SourceRunId = _selectedRun?.Id,
				BranchId = _branchId,
				GroupId = _groupId,
				ExpectedPaymentDate = _expectedPaymentDate is null
					? null : DateOnly.FromDateTime(_expectedPaymentDate.Value),
				SalaryFrom = DateOnly.TryParse(_salaryFrom, out var salaryFrom) ? salaryFrom : variablesFrom,
				SalaryTo = DateOnly.TryParse(_salaryTo, out var salaryTo) ? salaryTo : variablesTo,
				VariablesFrom = variablesFrom, VariablesTo = variablesTo,
				CutoffAt = _cutoff?.ToUniversalTime()
			};
			await PayrollRuns.CreateAsync(run, Actor);
			_runs = await ListRunsAsync();
			Snackbar.Add("تم إنشاء دورة تسوية — تُحسب على حركات التسوية فقط بلا راتب أساسي.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _creatingAdjustment = false; }
	}

	/// <summary>عرض الموظف بكوده واسمه بدل معرّفه (GUID) في جداول الدورة والصرف.
	/// يُرجع المعرّف فقط إن غاب الانضمام (سجل موظف محذوف/غير موجود).</summary>
	private static string EmployeeLabel(PayrollResult result) =>
		string.IsNullOrWhiteSpace(result.EmployeeCode)
			? result.EmployeeId.ToString()
			: $"{result.EmployeeCode} — {result.EmployeeName}";

	private async Task CalculateRunAsync(PayrollRun run)
	{
		if (_calculating) return;
		_calculating = true;
		try
		{
			var summary = await PayrollCalculation.CalculateRunAsync(run.Id, $"ui-{DateTime.UtcNow:yyyyMMddHHmmss}", Actor);
			_runs = await ListRunsAsync();
			// إعادة الحساب تستبدل النتائج والملاحظات: حدّث المعروض إن كانت الدورة مختارة.
			if (_selectedRun?.Id == run.Id)
				await SelectRunAsync(_runs.FirstOrDefault(r => r.Id == run.Id) ?? run);
			Snackbar.Add($"تم حساب الدورة لـ {summary.CalculatedCount} موظف.", Severity.Success);
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
			_runs = await ListRunsAsync();
		}
		finally
		{
			_calculating = false;
		}
	}

	private async Task SelectRunAsync(PayrollRun run)
	{
		_selectedRun = run;
		// تاريخ استحقاق القيد: افتراضياً آخر يوم في شهر نهاية فترة المرتب (0309).
		_accrualDate = new DateTime(run.SalaryTo.Year, run.SalaryTo.Month,
			DateTime.DaysInMonth(run.SalaryTo.Year, run.SalaryTo.Month));
		_results = await PayrollRuns.ListResultsAsync(run.Id);
		_hiddenTotals = await PayrollRuns.GetRegisterHiddenTotalsAsync(run.Id);
		_issues = await PayrollRuns.ListIssuesAsync(run.Id);
		_alerts = await PayrollAlerts.ListEnabledForRunAsync(run.Id);
		_stats = await PayrollRuns.GetRunEmployeeStatsAsync(run.Id);
		_runEmployees = await PayrollRuns.ListRunEmployeesAsync(run.Id);
		_payments = await PayrollRuns.ListPaymentsAsync(run.Id);
		_payMethods = await PayrollRuns.ListRunPaymentMethodsAsync(run.Id);
		await RefreshDraftPaymentFlagsAsync();
		_payBulkMethod = "";
		_payMethod = "";
		// تاريخ الدفع المتوقع للدورة (البند 7) هو الافتراضي في حواري الصرف بدل اليوم دائماً.
		_payBulkDate = run.ExpectedPaymentDate?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today;
		_payDate = _payBulkDate;
	}

	private async Task PayAsync()
	{
		if (_selectedRun is null) return;
		// بلا طريقة جماعية يُصرف بخطة التقسيم إن وُجدت (0288) وإلا ترفض الخدمة.
		try
		{
			var count = await PayrollRuns.PayRunAsync(_selectedRun.Id, _payBulkMethod, Actor, _payBulkDate);
			_selectedRun = await PayrollRuns.GetAsync(_selectedRun.Id);
			_runs = await ListRunsAsync();
			await RefreshDraftPaymentFlagsAsync();
			_payments = await PayrollRuns.ListPaymentsAsync(_selectedRun!.Id);
			Snackbar.Add($"تم صرف {count} دفعة.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>حفظ تعليق ملاحظة (0311) وتحديث القائمة والإحصاء.</summary>
	private async Task CommentIssueAsync((Guid IssueId, string? Comment) arg)
	{
		if (_selectedRun is null || Actor is null) return;
		try
		{
			await PayrollRuns.CommentIssueAsync(_selectedRun.Id, arg.IssueId, arg.Comment, Actor);
			_issues = await PayrollRuns.ListIssuesAsync(_selectedRun.Id);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>موافقة على ملاحظة أو إلغاؤها (0311) — تُغلقها مثل التجاوز.</summary>
	private async Task ApproveIssueAsync((Guid IssueId, bool Approved) arg)
	{
		if (_selectedRun is null || Actor is null) return;
		try
		{
			await PayrollRuns.ApproveIssueAsync(_selectedRun.Id, arg.IssueId, arg.Approved, Actor);
			_issues = await PayrollRuns.ListIssuesAsync(_selectedRun.Id);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>تجاوز ملاحظة بسبب مكتوب في الشاشة (نفس قاعدة شاشة المراجعة).</summary>
	private async Task OverrideIssueAsync(Guid issueId)
	{
		if (_selectedRun is null || Actor is null) return;
		if (string.IsNullOrWhiteSpace(_overrideReason))
		{
			Snackbar.Add("أدخل سبب التجاوز أولاً — التجاوز بلا سبب مرفوض.", Severity.Warning);
			return;
		}
		try
		{
			await PayrollRuns.OverrideIssueAsync(_selectedRun.Id, issueId, _overrideReason, Actor);
			_issues = await PayrollRuns.ListIssuesAsync(_selectedRun.Id);
			Snackbar.Add("تم تجاوز الملاحظة بسبب موثق.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task PostAsync()
	{
		if (_selectedRun is null || Actor?.UserId is not Guid userId) return;
		try
		{
			var count = await PayrollPosting.PostRunAsync(_selectedRun.Id, userId, Actor,
				_accrualDate is { } accrual ? DateOnly.FromDateTime(accrual) : null);
			_selectedRun = await PayrollRuns.GetAsync(_selectedRun.Id);
			_runs = await ListRunsAsync();
			Snackbar.Add(count == 0
				? "لا يوجد قيد استحقاق جديد — قيود فروع الدورة مرحّلة بالفعل."
				: $"تم ترحيل {count} قيد استحقاق — قيد لكل فرع.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task TransitionAsync(string targetStatus)
	{
		if (_selectedRun is null) return;
		try
		{
			_selectedRun = await PayrollRuns.TransitionAsync(_selectedRun.Id, _selectedRun.Version,
				targetStatus, null, Actor);
			_issues = await PayrollRuns.ListIssuesAsync(_selectedRun.Id);
			_runs = await ListRunsAsync();
			Snackbar.Add("تم تحديث حالة دورة المرتبات.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>إغلاق الدورة (البند 4): Paid أو PartiallyPaid فقط، بتأكيد — الدورة المغلقة
	/// نهائية ولا رجوع منها إلا بإعادة الفتح. الباقي غير المدفوع لدورة جزئية يبقى
	/// مستحقاً في الأستاذ (القرار 1)؛ والإغلاق بلا أي أثر محاسبي.</summary>
	private async Task CloseAsync()
	{
		if (_selectedRun is null || Actor is null) return;
		var confirmed = await DialogService.ShowMessageBoxAsync(T.T("payroll.runs.close"),
			T.T("payroll.runs.close_confirm"), yesText: T.T("payroll.runs.close"),
			cancelText: T.T("common.cancel"));
		if (confirmed != true) return;
		try
		{
			_selectedRun = await PayrollRuns.CloseAsync(_selectedRun.Id, _selectedRun.Version, Actor);
			_runs = await ListRunsAsync();
			Snackbar.Add(T.T("payroll.runs.close_success"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>إلغاء الدورة (البند 4): Draft أو NeedsCorrection فقط، بتأكيد وسبب اختياري
	/// (يُسجَّل في التدقيق) — بلا أي أثر محاسبي.</summary>
}
