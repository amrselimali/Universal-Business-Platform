using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Partners;

/// <summary>
/// حركات العميل من زر قبل اسمه في شاشة العملاء — الزيادة الأولى: الرصيد لكل
/// فرع وحجز الموعد والمتابعات، بالهوية برقم العميل لا بالاسم، وكل تبويب
/// بصلاحية عرض شاشته ويُخفى عند غيابها. البنية جاهزة لإضافة تبويبي
/// الإيصالات والجلسات المنفذة في الزيادة التالية بنفس النمط.
/// </summary>
public partial class CustomerMovementsDialog
{
    private const int MovementLimit = 100;

    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public Partner Customer { get; set; } = default!;

    [Inject] private ReservationService Reservations { get; set; } = default!;
    [Inject] private BookingService Bookings { get; set; } = default!;
    [Inject] private FollowUpService FollowUps { get; set; } = default!;
    [Inject] private BranchService Branches { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;

    private bool _loading = true;
    private string? _error;
    private bool _canBalance;
    private bool _canAppointments;
    private bool _canFollowUps;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private IReadOnlyList<CustomerServiceBalance> _balances =
        Array.Empty<CustomerServiceBalance>();
    private IReadOnlyList<Booking> _appointments = Array.Empty<Booking>();
    private bool _appointmentsTruncated;
    private IReadOnlyList<FollowUp> _followUps = Array.Empty<FollowUp>();
    private bool _followUpsTruncated;

    private decimal TotalUnpaid => _balances.Sum(b => b.TotalUnpaidAmount);
    private decimal TotalUnallocated => _balances.Sum(b => b.UnallocatedAdvanceAmount);

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var actor = await UserContext.RequireAsync();
            _canBalance = await Permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                              ActionCodes.View)
                          || await Permissions.HasAsync(actor, ScreenCodes.Reservations,
                              ActionCodes.View);
            _canAppointments = await Permissions.HasAsync(actor, ScreenCodes.SalesBookings,
                ActionCodes.View);
            _canFollowUps = await Permissions.HasAsync(actor, ScreenCodes.FollowUps,
                ActionCodes.View);
            _branches = await Branches.OptionsAsync(actor);
            var branchIds = _branches.Select(b => b.Id).ToArray();

            if (_canBalance) await LoadBalancesAsync(actor);
            if (_canAppointments) await LoadAppointmentsAsync(actor, branchIds);
            if (_canFollowUps) await LoadFollowUpsAsync(actor, branchIds);
        }
        catch (AppException ex) { _error = T.T(ex.Code); }
        catch (Exception) { _error = T.T("customer_movements.load_error"); }
        finally { _loading = false; }
    }

    /// <summary>
    /// رصيد كل فرع معروض للمستخدم بنفس استعلام رصيد الفرع الواحد القائم،
    /// حتى لا يختفي رصيد قديم في فرع لم يعد العميل مرتبطًا به؛
    /// يعرض الفروع ذات الرصيد فقط.
    /// </summary>
    private async Task LoadBalancesAsync(ActorContext actor)
    {
        var balances = new List<CustomerServiceBalance>();
        foreach (var branch in _branches)
        {
            var balance = await Reservations.GetCustomerServiceBalanceAsync(
                actor, branch.Id, Customer.Id);
            if (balance.Rows.Count > 0 || balance.UnallocatedAdvanceAmount != 0)
                balances.Add(balance);
        }
        _balances = balances;
    }

    /// <summary>أحدث مواعيد العميل برقمه، حتى حد العرض مع تنبيه عند التجاوز.</summary>
    private async Task LoadAppointmentsAsync(ActorContext actor, Guid[] branchIds)
    {
        var items = new List<Booking>();
        var total = 0;
        for (var page = 1; items.Count < MovementLimit; page++)
        {
            var result = await Bookings.ListAsync(actor, new BookingFilter
            {
                BranchIds = branchIds, CustomerId = Customer.Id,
                AppointmentOnly = true, ExcludeOpeningBalances = true, NewestFirst = true
            }, new PageRequest { Page = page, PageSize = PageRequest.MaxPageSize });
            total = result.Total;
            items.AddRange(result.Items);
            if (items.Count >= total || result.Items.Count == 0) break;
        }
        _appointments = items.Take(MovementLimit).ToList();
        _appointmentsTruncated = total > MovementLimit;
    }

    /// <summary>أحدث متابعات العميل برقمه، حتى حد العرض مع تنبيه عند التجاوز.</summary>
    private async Task LoadFollowUpsAsync(ActorContext actor, Guid[] branchIds)
    {
        var rows = await FollowUps.ListAsync(actor, null, limit: MovementLimit + 1,
            branchIds: branchIds, customerId: Customer.Id);
        _followUpsTruncated = rows.Count > MovementLimit;
        _followUps = rows.Take(MovementLimit).ToList();
    }

    private string BranchName(Guid branchId) =>
        _branches.FirstOrDefault(b => b.Id == branchId)?.NameAr ?? "—";

    private static string StatusKey(string status) => status switch
    {
        BookingStatuses.Confirmed => "confirmed",
        BookingStatuses.PartiallyDelivered => "partial",
        BookingStatuses.Completed => "completed",
        BookingStatuses.Cancelled => "cancelled",
        BookingStatuses.Expired => "expired",
        _ => "draft"
    };

    private static Color StatusColor(string status) => status switch
    {
        BookingStatuses.Completed => Color.Success,
        BookingStatuses.Cancelled or BookingStatuses.Expired => Color.Error,
        BookingStatuses.Confirmed or BookingStatuses.PartiallyDelivered => Color.Info,
        _ => Color.Warning
    };

    private void Close() => MudDialog.Close();
}
