using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Ubp.Web.Components.Shared;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Pos;

/// <summary>جزء من Terminal — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public partial class Terminal
{
    private async Task CheckoutCoreAsync(bool sendWhatsApp, bool draftOnly = false) =>
        await RunAsync(async () =>
    {
        if (_customerId == Guid.Empty || _branchId == Guid.Empty || _cart.Count == 0 ||
            _expiryDate is null)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        if (_cart.Any(l => l.NeedsDirectExecutor && l.EmployeeId is null))
        {
            Snackbar.Add(T.T("validation.direct_executor_required"), Severity.Warning);
            return;
        }
        if (_payments.Sum(p => p.Collected) + _unallocatedAdvanceUse
            > Total + UnallocatedAdvance)
        {
            Snackbar.Add(T.T("validation.pos_payment_exceeds_total"), Severity.Warning);
            return;
        }

        _busy = true;
        try
        {
            _lastLines = _cart.ToList();
            _lastNet = Net;
            _receipt = await Pos.CheckoutAsync(Actor!, new PosCheckoutInput
            {
                BranchId = _branchId, CustomerId = _customerId, WarehouseId = _warehouseId,
                DocDate = Fmt.Today, DraftOnly = draftOnly,
                ExpiresAt = Fmt.StartOfDay(_expiryDate.Value),
                Notes = string.IsNullOrWhiteSpace(_bookingNotes) ? null : _bookingNotes.Trim(),
                UnallocatedAdvanceAmount = UnallocatedAdvance,
                UnallocatedAdvanceUseAmount = _unallocatedAdvanceUse,
                Lines = _cart.Select(l => new PosLineInput
                {
                    ItemId = l.ItemId, UnitId = l.UnitId, Quantity = l.Qty2,
                    UnitPrice = l.Price9, OperationType = l.OperationType,
                    EmployeeId = l.EmployeeId
                }).ToList(),
                Payments = _payments.Where(p => p.Total > 0).Select(p => new PosPaymentInput
                {
                    TreasuryId = p.TreasuryId,
                    TreasuryMethodId = p.TreasuryMethodId ?? DefaultMethodIdOf(p.TreasuryId),
                    Amount = p.Total
                }).ToList()
            });

            if (sendWhatsApp && _receipt is not null)
            {
                var sent = 0;
                foreach (var voucher in _receipt.Vouchers)
                    if (await Pos.SendReceiptWhatsAppAsync(Actor!, voucher.VoucherId)) sent++;
                Snackbar.Add(T.T(sent > 0 ? "pos.whatsapp_queued" : "pos.whatsapp_unavailable"),
                    sent > 0 ? Severity.Success : Severity.Warning);
            }

            // لقطة الإيصال المحفوظ قبل إعادة ضبط الشاشة — عشان يفضل ظاهر تحت الفاتورة للطباعة والواتساب.
            _lastReceipt = _receipt;
            _lastCustomerPhone = _customerPhone;

            // إعادة الشاشة للوضع الافتراضي: عميل فاضي، تاريخ انتهاء افتراضي، تفاصيل مقفولة.
            _receipt = null;
            _customerId = Guid.Empty;
            _customerName = null;
            _customerPhone = null;
            _selectedCustomer = null;
            _customerSearch = "";
            _advanceAllowed = false;
            _expiryDate = Fmt.Today.AddMonths(6);
            _detailsExpanded = false;

            _cart.Clear();
            _payments.Clear();
            _unallocatedAdvanceOverride = null;
            _unallocatedAdvanceBalance = 0;
            _unallocatedAdvanceUse = 0;
            _showUnallocatedAdvanceUse = false;
            _bookingNotes = null;
            await SearchAsync();
        }
        finally { _busy = false; }
    });

    private async Task PrintAsync() => await JS.InvokeVoidAsync("ubpPrint");
}
