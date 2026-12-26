using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>
/// رصيد عميل من تقرير شفت — يُجلب من السيرفر عند فتح الحوار فقط: حي لحظة
/// الضغط إن كان الشفت مفتوحاً، ولقطة محفوظة عند إغلاقه إن كان مغلقاً،
/// بلا تحميل مسبق لأرصدة كل العملاء وبلا كاش بيانات.
/// </summary>
public partial class CustomerServiceBalanceDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public Guid ShiftId { get; set; }
    /// <summary>فرع الشاشة عند الفتح من «الخدمات المحجوزة» بلا شفت — 0359.</summary>
    [Parameter] public Guid BranchId { get; set; }
    [Parameter] public Guid CustomerId { get; set; }

    [Inject] private TreasuryService Treasury { get; set; } = default!;
    [Inject] private ReservationService Reservations { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;

    private CustomerServiceBalance? _balance;
    private string? _error;
    private bool _loading = true;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var actor = await UserContext.RequireAsync();
            _balance = ShiftId != Guid.Empty
                ? await Treasury.GetShiftCustomerBalanceAsync(actor, ShiftId, CustomerId)
                : await Reservations.GetCustomerServiceBalanceAsync(
                    actor, BranchId, CustomerId);
        }
        catch (AppException ex) { _error = T.T(ex.Code); }
        catch (Exception) { _error = T.T("customer_balance.load_error"); }
        finally { _loading = false; }
    }

    /// <summary>بيان مصدر الرصيد وتاريخه حتى لا يُظن الحي لقطة ولا العكس.</summary>
    private string SourceBanner() => _balance?.Source switch
    {
        CustomerBalanceSources.CloseSnapshot => T.T(
            "customer_balance.saved_at_close",
            _balance.CapturedAt is { } at ? Fmt.DateTime(at) : "—"),
        CustomerBalanceSources.LegacySnapshot => T.T(
            "customer_balance.saved_legacy",
            _balance.CapturedAt is { } at ? Fmt.DateTime(at) : "—"),
        CustomerBalanceSources.RepairSnapshot => T.T(
            "customer_balance.saved_repair",
            _balance.CapturedAt is { } at ? Fmt.DateTime(at) : "—"),
        CustomerBalanceSources.ReviewEditSnapshot => T.T(
            "customer_balance.saved_review_edit",
            _balance.CapturedAt is { } at2 ? Fmt.DateTime(at2) : "—"),
        CustomerBalanceSources.LiveNotInSnapshot =>
            T.T("customer_balance.not_in_snapshot"),
        _ => T.T("customer_balance.live_now")
    };

    private void Close() => MudDialog.Close();
}
