using MudBlazor;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// شاشة «الحضور والانصراف» (0277): تسجيل يومية يدوياً بالفرع والموظف (بحث بالكود/الاسم)
/// ووقت الدخول والخروج، وجدول يوميات يعرض التسجيل اليدوي واستيراد البصمة معاً، مع اختيار
/// فترة المتغيرات من دورة المرتبات وفلترة الفرع/الموظف/الأيام وأعمدة محسوبة
/// (ساعات الإضافي، ساعات التأخير، أيام الغياب).
/// </summary>
public partial class Attendance
{
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<PayrollRunWindow> _runs = Array.Empty<PayrollRunWindow>();
	private IReadOnlyList<PayrollAttendanceDayRow> _rows = Array.Empty<PayrollAttendanceDayRow>();

	// -- الإدخال اليدوي --
	private Guid? _entryBranchId;
	private Employee? _entryEmployee;
	private DateTime? _entryDate = DateTime.Today;
	/// <summary>الوقتان بنوع TimeSpan لأن MudTimePicker يعمل به (التحويل إلى TimeOnly عند الحفظ).</summary>
	private TimeSpan? _checkIn = new TimeSpan(9, 0, 0);
	private TimeSpan? _checkOut = new TimeSpan(17, 0, 0);

	// -- فترة المتغيرات + الفلترة --
	private Guid? _selectedRunId;
	private Guid? _filterBranchId;
	/// <summary>فلترة الموظفين: فارغة = الكل، وواحد مختار = هو فقط.</summary>
	private HashSet<Guid> _filterEmployeeIds = new();
	private DateTime? _filterFrom = DateTime.Today.AddDays(-31);
	private DateTime? _filterTo = DateTime.Today;
	private bool _busy;

	protected override string ScreenCode => ScreenCodes.PayrollAttendance;

	protected override async Task OnLoadAsync()
	{
		_branches = await Branches.ListAllActiveAsync();
		// كل الموظفين النشطين (الحضور للجميع لا منفذي الخدمات فقط) — والفلترة بالفرع
		// المختار في FilterEmployees كما كانت.
		_employees = await EmployeeOptions.ListActiveOptionsAsync(Array.Empty<Guid>(), true,
			includeSeniorManagement: Actor?.CanViewSeniorManagement ?? false);
		_runs = await Operations.ListRunWindowsAsync();
		if (_runs.Count > 0) ApplyRun(_runs[0]);
		await LoadRowsAsync();
	}

	/// <summary>ساعات العمل المحسوبة من الوقتين (دعامة الوردية الليلية) — للعرض والحفظ.</summary>
	private decimal? ComputedWorkedHours =>
		PayrollAttendanceHours.FromTimes(ToTimeOnly(_checkIn), ToTimeOnly(_checkOut));

	private static TimeOnly? ToTimeOnly(TimeSpan? value) =>
		value is { } time ? TimeOnly.FromTimeSpan(time) : null;

	private static TimeSpan? ToTimeSpan(TimeOnly? value) =>
		value is { } time ? time.ToTimeSpan() : null;

	private string RunWindowText => _selectedRunId is { } id && _runs.FirstOrDefault(r => r.Id == id) is { } run
		? $"فترة المتغيرات: {run.VariablesFrom:yyyy-MM-dd} → {run.VariablesTo:yyyy-MM-dd} (الحالة: {run.Status})"
		: "اختر دورة مرتبات لعرض فترة متغيراتها، أو استخدم فلترة الأيام.";

	private Task<IEnumerable<Employee>> SearchEntryEmployees(string value, CancellationToken ct) =>
		Task.FromResult(FilterEmployees(_entryBranchId, value));

	/// <summary>موظفو قائمة الفلترة: موظفو الفرع المختار، أو الكل بلا فرع.</summary>
	private IEnumerable<Employee> FilterEmployeeOptions =>
		_employees.Where(e => _filterBranchId is null || e.BranchId == _filterBranchId)
			.OrderBy(e => e.Code);

	private string FilterEmployeeLabel(Guid employeeId) =>
		EmployeeLabel(_employees.FirstOrDefault(e => e.Id == employeeId)) ?? "";

	private async Task OnFilterEmployeesChanged(IEnumerable<Guid> employeeIds)
	{
		_filterEmployeeIds = employeeIds.ToHashSet();
		await LoadRowsAsync();
	}

	private async Task OnFilterBranchChanged(Guid? branchId)
	{
		_filterBranchId = branchId;
		// المختار من فرع آخر يخرج من الفلترة حتى لا يعرض الجدول غير المعروض.
		var visible = FilterEmployeeOptions.Select(e => e.Id).ToHashSet();
		_filterEmployeeIds.IntersectWith(visible);
		await LoadRowsAsync();
	}

	/// <summary>نص عرض الموظف في البحث (كود — اسم).</summary>
	private static string? EmployeeLabel(Employee? employee) =>
		employee is null ? null : $"{employee.Code} — {employee.NameAr}";

	private IEnumerable<Employee> FilterEmployees(Guid? branchId, string? term)
	{
		var source = _employees.Where(e => branchId is null || e.BranchId == branchId)
			.OrderBy(e => e.Code);
		if (string.IsNullOrWhiteSpace(term)) return source.Take(30);
		var text = term.Trim();
		return source.Where(e =>
				e.Code.Contains(text, StringComparison.OrdinalIgnoreCase) ||
				e.NameAr.Contains(text, StringComparison.OrdinalIgnoreCase))
			.Take(30);
	}

	private void OnEntryBranchChanged(Guid? branchId)
	{
		_entryBranchId = branchId;
		if (_entryEmployee is not null && branchId is not null && _entryEmployee.BranchId != branchId)
			_entryEmployee = null;
	}

	private void OnRunSelected(Guid? runId)
	{
		_selectedRunId = runId;
		if (runId is { } id && _runs.FirstOrDefault(r => r.Id == id) is { } run)
		{
			ApplyRun(run);
			_ = LoadRowsAsync();
		}
	}

	/// <summary>تطبيق فترة المتغيرات وفرع الدورة على الفلترة.</summary>
	private void ApplyRun(PayrollRunWindow run)
	{
		_selectedRunId = run.Id;
		_filterFrom = run.VariablesFrom.ToDateTime(TimeOnly.MinValue);
		_filterTo = run.VariablesTo.ToDateTime(TimeOnly.MinValue);
		_filterBranchId = run.BranchId;
		_filterEmployeeIds.IntersectWith(FilterEmployeeOptions.Select(e => e.Id));
	}

	private async Task LoadRowsAsync()
	{
		_busy = true;
		try
		{
			var (from, to) = FilterRange();
			_rows = await Operations.ListAttendanceDaysAsync(from, to, _filterBranchId,
				_filterEmployeeIds.ToArray());
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private (DateOnly From, DateOnly To) FilterRange()
	{
		var from = DateOnly.FromDateTime(_filterFrom ?? DateTime.Today.AddDays(-31));
		var to = DateOnly.FromDateTime(_filterTo ?? DateTime.Today);
		return from <= to ? (from, to) : (to, from);
	}

	private async Task SaveAsync()
	{
		if (_entryEmployee is null)
		{ Snackbar.Add("اختر الموظف أولاً.", Severity.Warning); return; }
		if (_entryDate is null)
		{ Snackbar.Add("أدخل تاريخ اليومية.", Severity.Warning); return; }
		if (PayrollAttendanceHours.FromTimes(ToTimeOnly(_checkIn), ToTimeOnly(_checkOut)) is not { } hours)
		{ Snackbar.Add("وقت الدخول ووقت الخروج مطلوبان.", Severity.Warning); return; }

		_busy = true;
		try
		{
			var workDate = DateOnly.FromDateTime(_entryDate.Value);
			// عبر خدمة التصحيح: صلاحية تعديل، منع الكتابة فوق معتمد أو داخل
			// دورة معتمدة، جلب القائم من قاعدة البيانات، وتدقيق (0292).
			await Corrections.EditDayAsync(_entryEmployee.Id, workDate,
				ToTimeOnly(_checkIn)!.Value, ToTimeOnly(_checkOut)!.Value, Actor!);
			Snackbar.Add("تم حفظ يومية الحضور.", Severity.Success);
			await LoadRowsAsync();
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	/// <summary>تحميل سطر اليومية في نموذج التسجيل لتعديل وقتيه.</summary>
	private void EditRow(PayrollAttendanceDayRow row)
	{
		_entryBranchId = row.BranchId;
		// الموظف قد لا يكون في قائمة النشطين (غير نشط مثلاً) — يُبنى من السطر
		// نفسه حتى لا يفشل الحفظ بعد التعديل بطلب اختيار الموظف من جديد.
		_entryEmployee = _employees.FirstOrDefault(e => e.Id == row.EmployeeId)
			?? new Employee
			{
				Id = row.EmployeeId, Code = row.EmployeeCode ?? "",
				NameAr = row.EmployeeName ?? "", BranchId = row.BranchId
			};
		_entryDate = row.WorkDate.ToDateTime(TimeOnly.MinValue);
		_checkIn = ToTimeSpan(row.CheckIn);
		_checkOut = ToTimeSpan(row.CheckOut);
		Snackbar.Add($"تم تحميل يومية {row.EmployeeName} — {row.WorkDate:yyyy-MM-dd} " +
			"في نموذج التسجيل أعلى الشاشة: عدّل الوقتين ثم اضغط حفظ.", Severity.Info);
	}

	/// <summary>تطبيق قواعد الوردية على كل المعروض بنفس فلترة الفرع/الموظفين/الأيام.</summary>
	private async Task ApplyShiftRulesAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			var (from, to) = FilterRange();
			var result = await Shifts.ApplyForPeriodAsync(from, to, _filterBranchId,
				_filterEmployeeIds.ToArray(), Actor);
			await LoadRowsAsync();
			var message = $"تم تطبيق قواعد الوردية على {result.AppliedDays} يومية " +
				$"لعدد {result.Employees} موظف في الفترة المعروضة.";
			if (result.ApprovedSkippedDays > 0)
				message += $" وتُركت {result.ApprovedSkippedDays} يومية معتمدة كما هي — " +
					"للإعادة عليها: تراجع عن اعتماد الفترة ثم طبّق ثم اعتمد من جديد.";
			if (result.WithoutShiftDays > 0)
				message += $" و{result.WithoutShiftDays} يومية بلا وردية مسندة سارية فلم تُحسب.";
			Snackbar.Add(message, result.ApprovedSkippedDays > 0 || result.WithoutShiftDays > 0
				? Severity.Warning : Severity.Success);
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task ApproveAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			var (from, to) = FilterRange();
			var count = await Operations.ApproveAttendanceAsync(from, to,
				_filterEmployeeIds.ToArray(), Actor.UserId, _filterBranchId);
			await LoadRowsAsync();
			Snackbar.Add($"تم اعتماد {count} يومية في الفترة المعروضة.", Severity.Success);
		}
		catch (AppException ex) { ShowError(ex); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private static string StatusLabel(string status) => status switch
	{
		"processed" => "معالجة",
		"approved" => "معتمدة",
		"raw" => "خام",
		_ => status
	};
}
