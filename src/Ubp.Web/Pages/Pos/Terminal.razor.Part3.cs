using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Web.Pages.Pos;

/// <summary>
/// جزء جلسات الموظفين في نقطة البيع (0280): زر داخل جزء الفاتورة، نافذة اختيار
/// (موظف فرع الشفت ← خدمة ← كمية)، وتَسجيل فوري كحركة على الفاتورة والشفت.
/// كل الدوال هنا **جديدة** ولا تغيّر أي دالة أو معادلة قائمة في الفاتورة.
/// </summary>
public partial class Terminal
{
    /// <summary>رقم فاتورة نقطة البيع الحالية — يجمع جلسات نفس الفاتورة قبل الحفظ.</summary>
    private Guid _cartToken = Guid.CreateVersion7();
    private IReadOnlyList<EmployeeSession> _employeeSessions = Array.Empty<EmployeeSession>();
    /// <summary>لقطة جلسات الإيصال المحفوظ — تظهر على الإيصال بعد إعادة ضبط الشاشة.</summary>
    private IReadOnlyList<EmployeeSession> _lastSessions = Array.Empty<EmployeeSession>();

    /// <summary>جلسات فرع الفاتورة الحالي فقط — تغيير الفرع لا يعرض جلسات فرع آخر.</summary>
    private IReadOnlyList<EmployeeSession> VisibleEmployeeSessions =>
        _branchId == Guid.Empty
            ? _employeeSessions
            : _employeeSessions.Where(s => s.BranchId == _branchId).ToList();

    /// <summary>إجمالي مبالغ جلسات الموظفين في الفاتورة (على حساب الموظف — ليست من إجمالي العميل).</summary>
    private decimal EmployeeSessionsTotal =>
        Math.Round(VisibleEmployeeSessions.Sum(s => s.TotalAmount), 2,
            MidpointRounding.AwayFromZero);

    /// <summary>فتح نافذة تسجيل الجلسة (الموظف/الخدمة/الكمية) — خطوة واحدة بلا خطوات زيادة.</summary>
    private async Task OpenEmployeeSessionAsync()
    {
        if (_branchId == Guid.Empty) return;
        // لا شفت مفتوح في الفرع ⇒ رسالة واضحة بدل نافذة لا تُحفظ.
        if (!await Collections.HasOpenShiftAsync(Actor!, _branchId))
        {
            Snackbar.Add(T.T("pos.open_shift_first"), Severity.Warning);
            return;
        }
        var dialog = await Dialogs.ShowAsync<EmployeeSessionDialog>(T.T("pos.employee_sessions"),
            new DialogParameters
            {
                ["BranchId"] = _branchId,
                ["CustomerId"] = _customerId == Guid.Empty ? null : (Guid?)_customerId,
                ["CartToken"] = _cartToken,
                ["WarehouseId"] = _warehouseId
            },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if ((await dialog.Result) is { Canceled: false })
        {
            await LoadEmployeeSessionsAsync();
            Snackbar.Add(T.T("pos.session_registered"), Severity.Success);
        }
    }

    /// <summary>جلسات الفاتورة الحالية من الخادم (مسودة/مرحّلة مع الشفت).</summary>
    private async Task LoadEmployeeSessionsAsync()
    {
        _employeeSessions = await Sessions.ListForCartAsync(Actor!, _branchId, _cartToken);
    }

    /// <summary>حذف جلسة مسودة قبل الترحيل — المُرحَّلة تُعدَّل من تعديل بيانات الشفت.</summary>
    private async Task DeleteEmployeeSessionAsync(EmployeeSession session)
    {
        if (_busy) return;
        var confirmed = await Dialogs.ShowMessageBoxAsync(T.T("common.confirm_delete"),
            session.Display, yesText: T.T("common.delete"), cancelText: T.T("common.cancel"));
        if (confirmed != true) return;
        _busy = true;
        try
        {
            await Sessions.DeleteAsync(Actor!, session.Id);
            await LoadEmployeeSessionsAsync();
            Snackbar.Add(T.T("common.deleted"), Severity.Success);
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        finally { _busy = false; }
    }

    /// <summary>
    /// إتمام البيع كما هو تمامًا، ثم ربط جلسات هذه الفاتورة بالحجز الناتج (للتتبع على الفاتورة)
    /// وتفريغ رقم فاتورة جديد — لا يتغير أي منطق حسابي أو سداد.
    /// </summary>
    private async Task CheckoutWithSessionsAsync(bool sendWhatsApp, bool draftOnly = false)
    {
        var token = _cartToken;
        var customerId = _customerId;
        var previousBooking = _lastReceipt?.BookingId;
        await CheckoutCoreAsync(sendWhatsApp, draftOnly);

        var bookingId = _lastReceipt?.BookingId;
        if (bookingId is { } id && id != Guid.Empty && id != previousBooking)
        {
            try
            {
                await Sessions.AttachToBookingAsync(Actor!, _branchId, token, id, customerId);
            }
            catch (AppException) { /* لا يمنع ربط الجلسات إتمام البيع */ }
        }

        _lastSessions = _employeeSessions;
        _cartToken = Guid.CreateVersion7();
        _employeeSessions = Array.Empty<EmployeeSession>();
    }
}
