using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>
/// رصيد عميل من الخدمات في فرع الشفت — يُجلب من السيرفر عند فتح الحوار فقط
/// (زر الرصيد في تقرير الشفت)، بلا تحميل مسبق لأرصدة كل العملاء وبلا كاش بيانات.
/// </summary>
public partial class CustomerServiceBalanceDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public Guid BranchId { get; set; }
    [Parameter] public Guid CustomerId { get; set; }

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
            _balance = await Reservations.GetCustomerServiceBalanceAsync(
                actor, BranchId, CustomerId);
        }
        catch (AppException ex) { _error = T.T(ex.Code); }
        catch (Exception) { _error = T.T("customer_balance.load_error"); }
        finally { _loading = false; }
    }

    private void Close() => MudDialog.Close();
}
