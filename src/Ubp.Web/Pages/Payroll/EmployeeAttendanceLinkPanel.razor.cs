using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// «الوردية وربط ماكينة البصمة» في ملف الموظف (/payroll/employees): إسناد الوردية
/// وتطبيق قواعدها على يوميات الموظف، وربط كود الموظف في كل ماكينة بصمة بموظف النظام.
/// نُقل هنا من شاشة إعدادات الحضور لأن الربط يخص الموظف لا الجهاز.
/// </summary>
public partial class EmployeeAttendanceLinkPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter, EditorRequired] public Guid EmployeeId { get; set; }
	[Parameter] public string? EmployeeName { get; set; }
	/// <summary>الفاعل من الصفحة الحاضنة (بعد تحقق الصلاحية).</summary>
	[Parameter] public ActorContext? Actor { get; set; }
	/// <summary>صلاحية تعديل شاشة الحضور — الإسناد وتطبيق القواعد.</summary>
	[Parameter] public bool CanAssignShifts { get; set; }
	/// <summary>صلاحية تعديل شاشة إعدادات الحضور — ربط أكواد الماكينات.</summary>
	[Parameter] public bool CanEditDeviceCodes { get; set; }

	private IReadOnlyList<AttendanceShift> _shifts = Array.Empty<AttendanceShift>();
	private IReadOnlyList<AttendanceShiftAssignment> _assignments = Array.Empty<AttendanceShiftAssignment>();
	private IReadOnlyList<AttendanceDevice> _devices = Array.Empty<AttendanceDevice>();
	private IReadOnlyList<AttendanceDeviceEmployeeCode> _mappings = Array.Empty<AttendanceDeviceEmployeeCode>();
	private Guid? _shiftId;
	private DateTime? _effectiveFrom = DateTime.Today;
	private Guid? _deviceId;
	private string _deviceEmployeeCode = "";
	private bool _busy;
	private Guid _loadedEmployeeId;

	protected override async Task OnParametersSetAsync()
	{
		if (_loadedEmployeeId == EmployeeId && _shifts.Count > 0) return;
		_loadedEmployeeId = EmployeeId;
		await LoadAsync();
	}

	private async Task LoadAsync()
	{
		_shifts = await Shifts.ListAsync();
		_devices = (await Devices.ListDevicesAsync()).Where(d => d.IsActive).ToList();
		_deviceId ??= _devices.FirstOrDefault()?.Id;
		await ReloadEmployeeAsync();
	}

	private async Task ReloadEmployeeAsync()
	{
		_assignments = await Shifts.ListAssignmentsAsync(EmployeeId);
		_mappings = await Devices.ListMappingsByEmployeeAsync(EmployeeId);
	}

	private async Task AssignAsync()
	{
		if (Actor is null || _shiftId is not { } shiftId) return;
		_busy = true;
		try
		{
			var from = _effectiveFrom is null ? DateOnly.FromDateTime(DateTime.Today) : DateOnly.FromDateTime(_effectiveFrom.Value);
			await Shifts.AssignAsync(new AttendanceShiftAssignment
			{
				Id = Guid.NewGuid(), EmployeeId = EmployeeId, ShiftId = shiftId, EffectiveFrom = from
			}, Actor);
			await ReloadEmployeeAsync();
			Snackbar.Add($"تم إسناد الوردية سارية من {from:yyyy-MM-dd}.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task ApplyRulesAsync()
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			var date = DateOnly.FromDateTime(DateTime.Today);
			var applied = await Shifts.ApplyAsync(EmployeeId, date.AddDays(-31), date, Actor);
			Snackbar.Add($"تم تطبيق قواعد الوردية على {applied} يوم.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task SaveDeviceCodeAsync()
	{
		if (Actor is null || _deviceId is not { } deviceId) return;
		if (string.IsNullOrWhiteSpace(_deviceEmployeeCode))
		{ Snackbar.Add("أدخل كود الموظف لدى الماكينة.", Severity.Warning); return; }
		_busy = true;
		try
		{
			await Devices.UpsertMappingAsync(deviceId, _deviceEmployeeCode.Trim(), EmployeeId, Actor.UserId);
			await ReloadEmployeeAsync();
			_deviceEmployeeCode = "";
			Snackbar.Add("تم حفظ ربط كود الماكينة بالموظف.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
