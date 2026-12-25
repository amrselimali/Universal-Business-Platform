using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Ubp.Web.Pages.Partners;

namespace Ubp.Web.Pages.Sales;

/// <summary>شاشة عملاء فيس بوك: تسجيل ومتابعة، سطر واحد لكل رقم، وتكويد يدوي.</summary>
public partial class FacebookCustomers
{
    private MudTable<FacebookCustomer> _table = default!;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private HashSet<Guid> _branchIds = new();
    private HashSet<string> _statuses = new()
    {
        FacebookCustomerStatuses.Interested, FacebookCustomerStatuses.Closed,
        FacebookCustomerStatuses.Converted
    };
    private string? _filterPhone;
    private string? _filterName;
    private DateTime? _from;
    private DateTime? _to;

    private string _addName = "";
    private string _addPhone = "";
    private Guid _addBranchId;
    private string? _addService;
    private string _addStatus = FacebookCustomerStatuses.Interested;
    private string? _addNotes;
    private bool _addBusy;
    private bool _addExisting;
    private bool _addPhoneChecked;

    protected override string ScreenCode => ScreenCodes.FacebookCustomers;

    protected override async Task OnLoadAsync()
    {
        _branches = await Branches.OptionsAsync(Actor!);
        _branchIds = _branches.Select(b => b.Id).ToHashSet();
        _addBranchId = Actor!.CurrentBranchId is { } current &&
                       _branches.Any(b => b.Id == current)
            ? current
            : _branches.FirstOrDefault()?.Id ?? Guid.Empty;
    }

    private async Task<TableData<FacebookCustomer>> LoadServerData(TableState state,
        CancellationToken ct)
    {
        var result = await FacebookApi.ListAsync(Actor!, new FacebookCustomerFilter
        {
            Phone = _filterPhone, Name = _filterName,
            BranchIds = _branchIds.ToList(), Statuses = _statuses.ToList(),
            From = _from, To = _to
        }, new PageRequest { Page = state.Page + 1, PageSize = 25 }, ct);
        return new TableData<FacebookCustomer>
        {
            Items = result.Items, TotalItems = result.Total
        };
    }

    /// <summary>
    /// إدخال رقم التليفون في صف الإضافة يبحث عنه أولًا: المسجل يُحمَّل سطره
    /// الحالي للتحديث (لا سطر جديد)، وغير المسجل يُنشأ عند الحفظ.
    /// </summary>
    private async Task LookupPhoneAsync(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            _addExisting = false; _addPhoneChecked = false;
            return;
        }
        await RunAsync(async () =>
        {
            var row = await FacebookApi.FindByPhoneAsync(Actor!, phone);
            _addPhoneChecked = true;
            _addExisting = row is not null;
            if (row is null) return;
            _addName = row.Name;
            _addBranchId = row.BranchId;
            _addService = row.InterestedService;
            _addNotes = row.Notes;
            _addStatus = row.IsConverted
                ? FacebookCustomerStatuses.Interested : row.Status;
        });
    }

    private async Task AddAsync()
    {
        if (string.IsNullOrWhiteSpace(_addName) || string.IsNullOrWhiteSpace(_addPhone) ||
            _addBranchId == Guid.Empty)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(_addNotes))
        {
            Snackbar.Add(T.T("validation.facebook_customer_reply_required"),
                Severity.Warning);
            return;
        }
        _addBusy = true;
        try
        {
            await RunAsync(async () =>
            {
                var (_, created) = await FacebookApi.RegisterAsync(Actor!,
                    new FacebookCustomerInput
                    {
                        Name = _addName, Phone = _addPhone, BranchId = _addBranchId,
                        InterestedService = _addService, Status = _addStatus,
                        Notes = _addNotes
                    });
                _addName = ""; _addPhone = ""; _addService = null; _addNotes = null;
                _addExisting = false; _addPhoneChecked = false;
                _addStatus = FacebookCustomerStatuses.Interested;
                await _table.ReloadServerData();
                ShowSuccess(created
                    ? "sales.facebook_registered_done" : "sales.facebook_updated_done");
            });
        }
        finally { _addBusy = false; }
    }

    private string BranchLabel(Guid id) =>
        _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    /// <summary>
    /// نص الحالة المعروض في فلتر الاختيار المتعدد: من غيرها يعرض MudSelect
    /// القيم الخام (closed, converted) بدل الترجمة.
    /// </summary>
    private string StatusLabel(string status) =>
        T.T("sales.facebook_status_" + status);

    private Task OnBranchesChanged(IEnumerable<Guid> values)
    {
        _branchIds = values.ToHashSet();
        if (_branchIds.Count == 0) _branchIds = _branches.Select(b => b.Id).ToHashSet();
        return _table.ReloadServerData();
    }

    private Task OnStatusesChanged(IEnumerable<string> values)
    {
        _statuses = values.ToHashSet();
        return _table.ReloadServerData();
    }

    private Task OnFilterChangedAsync(string? value) => _table.ReloadServerData();
    private Task OnFromChanged(DateTime? value) { _from = value; return _table.ReloadServerData(); }
    private Task OnToChanged(DateTime? value) { _to = value; return _table.ReloadServerData(); }

    private static Color StatusColor(string status) => status switch
    {
        FacebookCustomerStatuses.Converted => Color.Success,
        FacebookCustomerStatuses.Closed => Color.Error,
        _ => Color.Info
    };

    /// <summary>المغلق أحمر خفيف والمكود أخضر خفيف والمهتم عادي.</summary>
    private static string RowClass(FacebookCustomer row, int index) => row.Status switch
    {
        FacebookCustomerStatuses.Closed => "ubp-row-closed",
        FacebookCustomerStatuses.Converted => "ubp-row-converted",
        _ => ""
    };

    private async Task HistoryAsync(FacebookCustomer row, string field)
    {
        var dialog = await Dialogs.ShowAsync<FacebookCustomerDetailDialog>(
            T.T("sales.facebook_history"),
            new DialogParameters
            {
                ["Customer"] = row, ["Mode"] = "history", ["Field"] = field
            },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        await dialog.Result;
    }

    private async Task BookingsAsync(FacebookCustomer row)
    {
        var dialog = await Dialogs.ShowAsync<FacebookCustomerDetailDialog>(
            T.T("sales.facebook_bookings"),
            new DialogParameters { ["Customer"] = row, ["Mode"] = "bookings" },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        await dialog.Result;
    }

    private async Task PaymentsAsync(FacebookCustomer row)
    {
        var dialog = await Dialogs.ShowAsync<FacebookCustomerDetailDialog>(
            T.T("sales.facebook_paid"),
            new DialogParameters { ["Customer"] = row, ["Mode"] = "payments" },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        await dialog.Result;
    }

    private async Task EditAsync(FacebookCustomer row)
    {
        var dialog = await Dialogs.ShowAsync<FacebookCustomerEditDialog>(
            T.T("common.edit"),
            new DialogParameters { ["Customer"] = row, ["Branches"] = _branches },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if ((await dialog.Result) is { Canceled: false })
        {
            await _table.ReloadServerData();
            ShowSuccess("common.saved");
        }
    }

    /// <summary>
    /// التكويد بحوار العميل العادي نفسه مملوءًا بالاسم والرقم والفرع،
    /// فتنطبق اشتراطات العميل العادي بالضبط، ثم يُربط السطر به.
    /// </summary>
    private async Task ConvertAsync(FacebookCustomer row)
    {
        var dialog = await Dialogs.ShowAsync<PartnerDialog>(
            T.T("sales.facebook_convert"),
            new DialogParameters
            {
                ["Kind"] = PartnerKind.Customer,
                ["Prefill"] = new PartnerInput
                {
                    NameAr = row.Name, Phone = row.Phone, WhatsAppPhone = row.Phone,
                    BranchId = row.BranchId, Notes = row.Notes
                }
            },
            new DialogOptions { MaxWidth = MaxWidth.Large, FullWidth = true });
        var result = await dialog.Result;
        if (result is { Canceled: false, Data: Partner saved })
        {
            await RunAsync(async () =>
            {
                await FacebookApi.LinkConvertedAsync(Actor!, row.Id, saved.Id);
                await _table.ReloadServerData();
                ShowSuccess("sales.facebook_converted_done");
            });
        }
    }
}
