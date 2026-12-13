using Ubp.Core.Models;
using Ubp.Core.Results;
using MudBlazor;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// الوضع الجماعي لحوار التحميل: تحميل لكل حجز بمعاملة واحدة، وقيمة كل حجز
/// قابلة للتعديل داخل حوار التحميل نفسه (ابتدائيًا مبلغ حوار التحصيل).
/// </summary>
public partial class BookingChargeDialog
{
    /// <summary>سطر دفعة قابل لتعديل قيمته في جدول حوار التحميل.</summary>
    private sealed class BatchRow
    {
        public Guid BookingId { get; init; }
        public string? BookingNo { get; init; }
        public decimal Amount { get; set; }
    }

    private readonly List<BatchRow> _batchRows = new();

    private void InitBatchRows()
    {
        _batchRows.Clear();
        if (BatchLines is null) return;
        foreach (var line in BatchLines)
            _batchRows.Add(new BatchRow
            {
                BookingId = line.BookingId, BookingNo = line.BookingNo,
                Amount = line.Amount
            });
    }

    private async Task SaveBatchAsync()
    {
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var inputs = _batchRows.Select(line => new BookingChargeInput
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
