using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Web.Pages.Sales;

namespace Ubp.Web.Pages.Pos;

/// <summary>
/// تحميل على موظف / على حساب من حوار تحصيل الخدمات المحجوزة وحده (0283):
/// المبالغ المدخلة لكل حجز مختار هي مبالغ التحميل، واختيار الموظف+النوع أو
/// الحساب مرة واحدة في حوار التحميل، فيُنشأ تحميل لكل حجز بمعاملة واحدة
/// وبلا أي سطر دفع خزينة. بعد النجاح تُعاد قراءة الصفوف بالمتبقي الجديد.
/// </summary>
public partial class CollectBookingsDialog
{
    [Inject] private IDialogService Dialogs { get; set; } = default!;

    private async Task ChargeAsync(string kind)
    {
        // التحميل على موظف/حساب بسقف متبقي كل حجز؛ الزيادة فوقه دفعة مقدمة
        // غير مخصصة نقدية لا تدخل التحميل.
        var lines = _rows.Where(r => r.Selected && r.Amount > 0)
            .Select(r => new BookingChargeBatchLine(r.BookingId, r.BookingNo,
                Math.Min(r.Amount, r.RemainingAmount)))
            .Where(l => l.Amount > 0)
            .ToList();
        if (_busy || lines.Count == 0) return;
        var dialog = await Dialogs.ShowAsync<BookingChargeDialog>(
            T.T("booking_charge.title"),
            new DialogParameters
            {
                ["BranchId"] = BranchId,
                ["BookingId"] = lines[0].BookingId,
                ["CustomerName"] = CustomerName,
                ["InitialKind"] = kind,
                ["CanChargeEmployee"] = _canChargeEmployee,
                ["CanChargeAccount"] = _canChargeAccount,
                ["BatchLines"] = lines
            },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if ((await dialog.Result) is { Canceled: false })
        {
            try
            {
                var actor = await UserContext.RequireAsync();
                await ReloadRowsAsync(actor);
            }
            catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        }
    }
}
