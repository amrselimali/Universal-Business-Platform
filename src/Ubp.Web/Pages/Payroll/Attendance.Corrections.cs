using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// تصحيحات الحضور في الشاشة (0292): حذف بصمة/يوم، تراجع اعتماد، تعديل فترة —
/// كلها بسبب إلزامي حيث يلزم، وبصلاحيات الشاشة، عبر AttendanceCorrectionService.
/// </summary>
public partial class Attendance
{
    private bool _reasonVisible;
    private string _reasonTitle = "";
    private string _reasonText = "";
    private Func<string, Task>? _reasonAction;

    private bool _punchesVisible;
    private PayrollAttendanceDayRow? _punchRow;
    private IReadOnlyList<AttendanceIngestLogRow> _punches = Array.Empty<AttendanceIngestLogRow>();

    private void AskReason(string title, Func<string, Task> action)
    {
        _reasonTitle = title;
        _reasonText = "";
        _reasonAction = action;
        _reasonVisible = true;
    }

    private async Task ConfirmReasonAsync()
    {
        if (string.IsNullOrWhiteSpace(_reasonText))
        { Snackbar.Add("السبب إلزامي.", Severity.Warning); return; }
        _reasonVisible = false;
        if (_reasonAction is not null) await _reasonAction(_reasonText.Trim());
    }

    private async Task RunCorrectionAsync(Func<Task<string>> action)
    {
        if (Actor is null) return;
        _busy = true;
        try
        {
            Snackbar.Add(await action(), Severity.Success);
            await LoadRowsAsync();
        }
        catch (AppException ex) { ShowError(ex); }
        catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
        finally { _busy = false; }
    }

    private void DeleteDay(PayrollAttendanceDayRow row) =>
        AskReason($"حذف يوم {row.EmployeeName} — {row.WorkDate:yyyy-MM-dd} مع بصماته",
            reason => RunCorrectionAsync(async () =>
            {
                await Corrections.DeleteDayAsync(row.EmployeeId, row.WorkDate, reason, Actor!);
                return "تم حذف اليوم وبصماته.";
            }));

    private void UnapproveDay(PayrollAttendanceDayRow row) =>
        AskReason($"تراجع عن اعتماد يوم {row.EmployeeName} — {row.WorkDate:yyyy-MM-dd}",
            reason => RunCorrectionAsync(async () =>
            {
                var count = await Corrections.UnapproveAsync(row.WorkDate, row.WorkDate,
                    new[] { row.EmployeeId }, reason, Actor!);
                return $"تم التراجع عن اعتماد {count} يومية.";
            }));

    private void UnapprovePeriod()
    {
        var (from, to) = FilterRange();
        AskReason($"تراجع عن اعتماد يوميات الفترة {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd}",
            reason => RunCorrectionAsync(async () =>
            {
                var count = await Corrections.UnapproveAsync(from, to,
                    _filterEmployeeIds.ToArray(), reason, Actor!, _filterBranchId);
                return $"تم التراجع عن اعتماد {count} يومية في الفترة المعروضة.";
            }));
    }

    private async Task ShowPunchesAsync(PayrollAttendanceDayRow row)
    {
        if (Actor is null) return;
        try
        {
            _punchRow = row;
            _punches = await Corrections.ListDayPunchesAsync(row.EmployeeId, row.WorkDate, Actor);
            _punchesVisible = true;
        }
        catch (AppException ex) { ShowError(ex); }
        catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
    }

    private void DeletePunch(AttendanceIngestLogRow punch)
    {
        if (_punchRow is null) return;
        var row = _punchRow;
        _punchesVisible = false;
        AskReason($"حذف بصمة {(punch.Direction == "in" ? "دخول" : "خروج")} " +
                  $"{punch.EventLocalTime?.ToString("HH:mm") ?? punch.EventTimestamp.ToString("HH:mm")}",
            reason => RunCorrectionAsync(async () =>
            {
                await Corrections.DeletePunchAsync(punch.Id, row.EmployeeId, row.WorkDate,
                    reason, Actor!);
                return "تم حذف البصمة وإعادة حساب اليوم.";
            }));
    }

    /// <summary>تطبيق وقتي الإدخال اليدوي على أيام الموظف المختار في فترة الفلترة.</summary>
    private async Task EditRangeAsync()
    {
        if (_entryEmployee is null)
        { Snackbar.Add("اختر الموظف أولاً.", Severity.Warning); return; }
        if (ToTimeOnly(_checkIn) is not { } checkIn || ToTimeOnly(_checkOut) is not { } checkOut)
        { Snackbar.Add("وقت الدخول ووقت الخروج مطلوبان.", Severity.Warning); return; }
        var (from, to) = FilterRange();
        await RunCorrectionAsync(async () =>
        {
            var count = await Corrections.EditRangeAsync(_entryEmployee.Id, from, to,
                checkIn, checkOut, Actor!);
            return $"تم تعديل {count} يوم للموظف في الفترة.";
        });
    }

    private bool CanDelete => Can(ActionCodes.Delete);
    private bool CanApprove => Can(ActionCodes.Approve);
    private bool CanEdit => Can(ActionCodes.Edit);
}
