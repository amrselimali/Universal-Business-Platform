using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// قسم «سياسات الحضور والانصراف» داخل شاشة إعدادات الحضور: تعريف الوردية وتعديل
/// الورديات المسجلة (بالمُعرِّف) + إيقاف/تفعيل. ربط الموظف بالوردية وتطبيق
/// القواعد انتقل إلى شاشة الموظف (EmployeeAttendanceLinkPanel).
/// </summary>
public partial class AttendanceShiftPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	/// <summary>الفاعل من الصفحة الحاضنة — الحفظ والتعديل عمليات مسجَّلة.</summary>
	[Parameter] public ActorContext? Actor { get; set; }

	private IReadOnlyList<AttendanceShift> _shifts = Array.Empty<AttendanceShift>();
	/// <summary>مُعرِّف الوردية الجاري تعديلها؛ null = تعريف وردية جديدة.</summary>
	private Guid? _editingId;
	private string _shiftCode = "";
	private string _shiftName = "";
	private string _shiftStart = "09:00";
	private string _shiftEnd = "17:00";
	private int _shiftBreak;
	private int _shiftGrace = 10;
	private int _shiftOt = 15;
	private bool _shiftNight;
	/// <summary>أساس حساب التأخير/الغياب: توقيت الشفت أو مواعيد الموظفين (0273).</summary>
	private string _shiftLateBasis = AttendanceShiftBases.Shift;
	/// <summary>أساس حساب الإضافي: عدد ساعات الوردية أو مواعيد الموظفين (0273).</summary>
	private string _shiftOvertimeBasis = AttendanceShiftBases.Shift;
	// -- قواعد الحساب على الوردية (0275/0276) --
	private bool _shiftWeekendAsOvertime;
	private string _shiftWeekendMultiplierMode = PayrollWeekendMultiplierModes.Double;
	private bool _shiftOvertimeEnabled = true;
	private bool _shiftLatenessEnabled = true;
	// -- أسعار وتقويم القاعدة الواحدة سابقاً، انتقلت للوردية (0276) --
	private bool _shiftAbsenceEnabled = true;
	private string _shiftAbsenceBasis = PayrollAttendanceBases.Gross;
	private decimal _shiftOvertimeMultiplier = 1m;
	private string _shiftProrationMethod = PayrollProrationMethods.Calendar;
	private HashSet<DayOfWeek> _shiftWeekendDays = new(PayrollWeekendDays.Default);
	// -- المرحلة 1 (0286): كلها معطّلة افتراضياً حتى تُفعَّل من هنا --
	private string _shiftDayDeductionBasis = PayrollDayDeductionBases.PeriodDays;
	private decimal? _shiftDayDeductionDivisor;
	private bool _shiftIncompleteEnabled;
	private string _shiftIncompleteThreshold = "";
	private bool _shiftApplyInCycle;
	private bool _shiftLatenessByArrival;
	private decimal? _shiftTier2Threshold;
	private decimal? _shiftTier2Multiplier;
	private int _shiftRestDayAllowance;
	private string _shiftNoAttendanceAlert = PayrollNoAttendanceAlertModes.Off;
	private bool _shiftPaidLeaveClears;

	/// <summary>ساعات يوم العمل المشتقة من حقول النموذج — للعرض فقط (لا حقل مستقل).</summary>
	private decimal ShiftHoursPerDay
	{
		get
		{
			if (!TimeOnly.TryParse(_shiftStart, out var start) || !TimeOnly.TryParse(_shiftEnd, out var end))
				return 0m;
			var minutes = (end.Hour * 60 + end.Minute) - (start.Hour * 60 + start.Minute);
			if (minutes <= 0) minutes += 24 * 60;
			minutes = Math.Max(0, minutes - Math.Max(0, _shiftBreak));
			return decimal.Round(minutes / 60m, 2);
		}
	}
	private bool _shiftActive = true;

	protected override async Task OnInitializedAsync() => await LoadAsync();

	private async Task LoadAsync() => _shifts = await Shifts.ListAsync();

	/// <summary>تحميل وردية مسجَّلة في النموذج للتعديل (نفس الصف يُحدَّث ولا يُكرَّر).</summary>
	private void EditShiftAsync(AttendanceShift shift)
	{
		_editingId = shift.Id;
		_shiftCode = shift.Code;
		_shiftName = shift.NameAr;
		_shiftStart = shift.StartTime;
		_shiftEnd = shift.EndTime;
		_shiftBreak = shift.BreakMinutes;
		_shiftGrace = shift.GraceMinutes;
		_shiftOt = shift.OvertimeAfterMinutes;
		_shiftNight = shift.CrossesMidnight;
		_shiftLateBasis = AttendanceShiftBases.Normalize(shift.LateBasis);
		_shiftOvertimeBasis = AttendanceShiftBases.Normalize(shift.OvertimeBasis);
		_shiftWeekendAsOvertime = shift.WeekendAsOvertime;
		_shiftWeekendMultiplierMode = PayrollWeekendMultiplierModes.Normalize(shift.WeekendMultiplierMode);
		_shiftOvertimeEnabled = shift.OvertimeEnabled;
		_shiftLatenessEnabled = shift.LatenessDeductionEnabled;
		_shiftAbsenceEnabled = shift.AbsenceDeductionEnabled;
		_shiftAbsenceBasis = PayrollAttendanceBases.Normalize(shift.AbsenceBasis);
		_shiftOvertimeMultiplier = shift.OvertimeMultiplier;
		_shiftProrationMethod = PayrollProrationMethods.Normalize(shift.ProrationMethod);
		var weekend = PayrollWeekendDays.Parse(shift.WeekendDays);
		_shiftWeekendDays = new HashSet<DayOfWeek>(weekend.Count > 0 ? weekend : PayrollWeekendDays.Default);
		_shiftDayDeductionBasis = PayrollDayDeductionBases.Normalize(shift.DayDeductionBasis);
		_shiftDayDeductionDivisor = shift.DayDeductionDivisor;
		_shiftIncompleteEnabled = shift.IncompletePunchEnabled;
		_shiftIncompleteThreshold = shift.IncompleteThresholdTime ?? "";
		_shiftApplyInCycle = shift.ApplyRulesInCycle;
		_shiftLatenessByArrival = shift.LatenessByArrivalEnabled;
		_shiftTier2Threshold = shift.OvertimeTier2ThresholdHours;
		_shiftTier2Multiplier = shift.OvertimeTier2Multiplier;
		_shiftRestDayAllowance = shift.RestDayAllowance;
		_shiftNoAttendanceAlert = PayrollNoAttendanceAlertModes.Normalize(shift.NoAttendanceAlertMode);
		_shiftPaidLeaveClears = shift.PaidLeaveClearsAbsence;
		_shiftActive = shift.IsActive;
	}

	private void CancelEdit() => ResetForm();

	/// <summary>وصف أساس الحساب للعرض في الجدول.</summary>
	private static string BasisLabel(string? basis) =>
		AttendanceShiftBases.UsesAppointments(basis) ? "مواعيد الموظفين" : "توقيت الشفت";

	/// <summary>وصف قاعدة حضور العطلة ومعاملها للعرض في الجدول.</summary>
	private static string WeekendSummary(AttendanceShift shift)
	{
		if (!shift.WeekendAsOvertime) return "لا";
		var mode = PayrollWeekendMultiplierModes.Normalize(shift.WeekendMultiplierMode) switch
		{
			PayrollWeekendMultiplierModes.Overtime => "نفس معامل الإضافي",
			PayrollWeekendMultiplierModes.Normal => "بلا مضاعفة",
			_ => "×2"
		};
		return $"نعم ({mode})";
	}

	/// <summary>وصف خصم الغياب وأساسه للعرض في الجدول (0276).</summary>
	private static string AbsenceSummary(AttendanceShift shift) =>
		!shift.AbsenceDeductionEnabled
			? "لا يوجد"
			: string.Equals(PayrollAttendanceBases.Normalize(shift.AbsenceBasis),
				PayrollAttendanceBases.Insurable, StringComparison.Ordinal)
				? "مفعّل — تأميني"
				: "مفعّل — إجمالي";

	/// <summary>وصف التنسيب وأيام العطلة للعرض في الجدول (0276).</summary>
	private static string ProrationSummary(AttendanceShift shift)
	{
		var method = string.Equals(PayrollProrationMethods.Normalize(shift.ProrationMethod),
			PayrollProrationMethods.WorkingDays, StringComparison.Ordinal) ? "أيام عمل" : "تقويمي";
		var days = PayrollWeekendDays.Parse(shift.WeekendDays);
		var weekend = days.Count == 0
			? "بلا عطلة"
			: string.Join("، ", days.Select(WeekendDayLabel));
		return $"{method} · {weekend}";
	}

	/// <summary>اسم عطلة الأسبوع بالعربية لحقل أيام العطلة.</summary>
	private static string WeekendDayLabel(DayOfWeek day) => day switch
	{
		DayOfWeek.Saturday => "السبت",
		DayOfWeek.Sunday => "الأحد",
		DayOfWeek.Monday => "الاثنين",
		DayOfWeek.Tuesday => "الثلاثاء",
		DayOfWeek.Wednesday => "الأربعاء",
		DayOfWeek.Thursday => "الخميس",
		DayOfWeek.Friday => "الجمعة",
		_ => day.ToString()
	};

	private void OnShiftWeekendDaysChanged(IEnumerable<DayOfWeek> days) =>
		_shiftWeekendDays = new HashSet<DayOfWeek>(days);

	private void ResetForm()
	{
		_editingId = null;
		_shiftCode = "";
		_shiftName = "";
		_shiftStart = "09:00";
		_shiftEnd = "17:00";
		_shiftBreak = 0;
		_shiftGrace = 10;
		_shiftOt = 15;
		_shiftNight = false;
		_shiftLateBasis = AttendanceShiftBases.Shift;
		_shiftOvertimeBasis = AttendanceShiftBases.Shift;
		_shiftWeekendAsOvertime = false;
		_shiftWeekendMultiplierMode = PayrollWeekendMultiplierModes.Double;
		_shiftOvertimeEnabled = true;
		_shiftLatenessEnabled = true;
		_shiftAbsenceEnabled = true;
		_shiftAbsenceBasis = PayrollAttendanceBases.Gross;
		_shiftOvertimeMultiplier = 1m;
		_shiftProrationMethod = PayrollProrationMethods.Calendar;
		_shiftWeekendDays = new HashSet<DayOfWeek>(PayrollWeekendDays.Default);
		_shiftDayDeductionBasis = PayrollDayDeductionBases.PeriodDays;
		_shiftDayDeductionDivisor = null;
		_shiftIncompleteEnabled = false;
		_shiftIncompleteThreshold = "";
		_shiftApplyInCycle = false;
		_shiftLatenessByArrival = false;
		_shiftTier2Threshold = null;
		_shiftTier2Multiplier = null;
		_shiftRestDayAllowance = 0;
		_shiftNoAttendanceAlert = PayrollNoAttendanceAlertModes.Off;
		_shiftPaidLeaveClears = false;
		_shiftActive = true;
	}

	private async Task SaveShiftAsync()
	{
		if (Actor is null) return;
		if (string.IsNullOrWhiteSpace(_shiftCode) || string.IsNullOrWhiteSpace(_shiftName))
		{ Snackbar.Add("كود الوردية واسمها مطلوبان.", Severity.Warning); return; }
		if (!TimeOnly.TryParse(_shiftStart, out _) || !TimeOnly.TryParse(_shiftEnd, out _))
		{ Snackbar.Add("وقت البداية/النهاية يجب أن يكون بصيغة HH:mm.", Severity.Warning); return; }
		if (!string.IsNullOrWhiteSpace(_shiftIncompleteThreshold)
			&& !TimeOnly.TryParse(_shiftIncompleteThreshold.Trim(), out _))
		{ Snackbar.Add("حد وقت البصمة الناقصة يجب أن يكون بصيغة HH:mm أو فارغاً.", Severity.Warning); return; }
		if (_shiftDayDeductionBasis == PayrollDayDeductionBases.FixedDivisor
			&& _shiftDayDeductionDivisor is not > 0)
		{ Snackbar.Add("أدخل المقسوم الثابت لخصم اليوم (أكبر من صفر، مثال 30).", Severity.Warning); return; }
		if ((_shiftTier2Threshold is null) != (_shiftTier2Multiplier is null))
		{ Snackbar.Add("شريحة الإضافي الثانية تحتاج الحدّ والمعامل معاً أو تركهما فارغين.", Severity.Warning); return; }
		try
		{
			var isEdit = _editingId is not null;
			await Shifts.UpsertAsync(new AttendanceShift
			{
				Id = _editingId ?? Guid.Empty, Code = _shiftCode.Trim(), NameAr = _shiftName.Trim(),
				StartTime = _shiftStart.Trim(), EndTime = _shiftEnd.Trim(),
				BreakMinutes = _shiftBreak, GraceMinutes = _shiftGrace,
				OvertimeAfterMinutes = _shiftOt, CrossesMidnight = _shiftNight,
				LateBasis = _shiftLateBasis,
				OvertimeBasis = _shiftOvertimeBasis,
				WeekendAsOvertime = _shiftWeekendAsOvertime,
				WeekendMultiplierMode = _shiftWeekendMultiplierMode,
				OvertimeEnabled = _shiftOvertimeEnabled,
				LatenessDeductionEnabled = _shiftLatenessEnabled,
				AbsenceDeductionEnabled = _shiftAbsenceEnabled,
				AbsenceBasis = _shiftAbsenceBasis,
				OvertimeMultiplier = _shiftOvertimeMultiplier,
				ProrationMethod = _shiftProrationMethod,
				WeekendDays = PayrollWeekendDays.Format(_shiftWeekendDays),
				DayDeductionBasis = _shiftDayDeductionBasis,
				DayDeductionDivisor = _shiftDayDeductionDivisor,
				IncompletePunchEnabled = _shiftIncompleteEnabled,
				IncompleteThresholdTime = string.IsNullOrWhiteSpace(_shiftIncompleteThreshold)
					? null : _shiftIncompleteThreshold.Trim(),
				ApplyRulesInCycle = _shiftApplyInCycle,
				LatenessByArrivalEnabled = _shiftLatenessByArrival,
				OvertimeTier2ThresholdHours = _shiftTier2Threshold,
				OvertimeTier2Multiplier = _shiftTier2Multiplier,
				RestDayAllowance = Math.Max(0, _shiftRestDayAllowance),
				NoAttendanceAlertMode = _shiftNoAttendanceAlert,
				PaidLeaveClearsAbsence = _shiftPaidLeaveClears,
				IsActive = _shiftActive
			}, Actor);
			await LoadAsync();
			ResetForm();
			Snackbar.Add(isEdit ? "تم تحديث الوردية." : "تم حفظ الوردية.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}

