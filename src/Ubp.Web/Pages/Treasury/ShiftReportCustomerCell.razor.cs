using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>
/// خلية العميل في أول صف تقرير الشفت: زر أيقونة فقط لعرض رصيد خدمات العميل
/// في فرع الشفت، يظهر فقط لصف فيه عميل حقيقي ولا يظهر في الطباعة.
/// </summary>
public partial class ShiftReportCustomerCell
{
    [Parameter] public ShiftCollectionRow Row { get; set; } = new();
    [Parameter] public Guid BranchId { get; set; }
    [Parameter] public bool PrintMode { get; set; }
    /// <summary>علامة Audit قبل زر الرصيد — شفت مغلق تحت المراجعة/معتمد ولمن له صلاحيتها فقط.</summary>
    [Parameter] public Guid ShiftId { get; set; }
    [Parameter] public bool ShowAudit { get; set; }
    [Parameter] public bool AuditEditable { get; set; }

    [Inject] private IDialogService Dialogs { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;

    /// <summary>يفتح رصيد العميل؛ يُجلب عند الضغط فقط من السيرفر بلا كاش بيانات.</summary>
    private async Task ShowCustomerBalanceAsync(Guid customerId)
    {
        await Dialogs.ShowAsync<CustomerServiceBalanceDialog>(
            T.T("customer_balance.title"), new DialogParameters
            {
                ["BranchId"] = BranchId,
                ["CustomerId"] = customerId
            }, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
    }
}
