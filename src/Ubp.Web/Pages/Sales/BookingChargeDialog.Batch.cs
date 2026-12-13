using Ubp.Core.Models;
using Ubp.Core.Results;
using MudBlazor;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Sales;

/// <summary>الوضع الجماعي لحوار التحميل: تحميل لكل حجز بمبلغه المدخل، بمعاملة واحدة.</summary>
public partial class BookingChargeDialog
{
    private async Task SaveBatchAsync()
    {
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var inputs = BatchLines!.Select(line => new BookingChargeInput
            {
                BranchId = BranchId,
                BookingId = line.BookingId,
                ChargeKind = _kind,
                EmployeeId = _kind == BookingChargeKinds.Employee ? _employee!.Id : null,
                EmployeeChargeType = _kind == BookingChargeKinds.Employee
                    ? _chargeType : null,
                DebitAccountId = _kind == BookingChargeKinds.Account ? _account!.Id : null,
                Amount = line.Amount,
                DocDate = DateTime.Today,
                Notes = string.IsNullOrWhiteSpace(_notes) ? null : _notes.Trim()
            }).ToList();
            await Charges.CreateBatchAsync(actor, inputs);
            Snackbar.Add(T.T("booking_charge.created"), Severity.Success);
            // الإغلاق بنجاح: حوار التحصيل يعيد تحميل صفوفه بالمتبقي الجديد.
            MudDialog.Close(DialogResult.Ok(true));
        }
        catch (AppException ex) { Snackbar.Add(ErrorText.Of(T, ex), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _busy = false; }
    }
}
