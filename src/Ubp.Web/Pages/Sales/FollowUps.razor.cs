using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Sales;

public partial class FollowUps
{
    [Inject] private FollowUpService FollowUpApi { get; set; } = default!;
    [Inject] private PartnerService Partners { get; set; } = default!;
    [Inject] private BranchService BranchApi { get; set; } = default!;
    [Inject] private IDisplayFormatter Fmt { get; set; } = default!;
    [Inject] private IDialogService Dialogs { get; set; } = default!;

    private IReadOnlyList<FollowUp> _items = Array.Empty<FollowUp>();
    private IReadOnlyList<Partner> _customers = Array.Empty<Partner>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private FollowUpInput _input = new();
    private DateTime? _dueDate;
    private DateTime? _from;
    private DateTime? _to;
    private string? _status = FollowUpStatuses.Pending;
    private string? _customerSearch;
    /// <summary>فروع فلتر شاشة المتابعات — الافتراضي الفروع المصرح بها (المربوطة) للمستخدم.</summary>
    private HashSet<Guid> _branchIds = new();
    private bool _busy;

    protected override string ScreenCode => ScreenCodes.FollowUps;

    protected override async Task OnLoadAsync()
    {
        _from ??= Fmt.Today;
        _to ??= Fmt.Today;
        _customers = (await Partners.ListAsync(Actor!, PartnerKind.Customer,
            new PageRequest { Page = 1, PageSize = 50 }, null)).Items;
        // نموذج الإضافة يبدأ فارغًا بالكامل (العميل والتاريخ والملاحظة).
        _input.CustomerId = Guid.Empty;
        _branches = await BranchApi.OptionsAsync(Actor!);
        // الافتراضي: الفروع المصرح بها/المربوطة للمستخدم (لكل الفروع في حالة المدير العام).
        _branchIds = _branches.Select(b => b.Id).ToHashSet();
        await ReloadAsync();
    }

    private async Task ReloadAsync() => await RunAsync(async () =>
    {
        // لا يمكن ترك الفلتر بلا فرع: نعود تلقائيًا إلى فروع المستخدم المتاحة.
        if (_branchIds.Count == 0) _branchIds = _branches.Select(b => b.Id).ToHashSet();
        _items = await FollowUpApi.ListAsync(Actor!, _status, _from, _to, _customerSearch,
            branchIds: _branchIds.ToArray());
    });

    private string BranchLabel(Guid id) =>
        _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    /// <summary>سطر التواصل تحت اسم العميلة: التليفون، و«واتساب:» لو مختلف عنه؛
    /// رقم واحد بس لو متساويين أو واحد بس موجود؛ null لو مفيش أرقام خالص.</summary>
    private static string? ContactLine(string? phone, string? whatsApp)
    {
        phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        whatsApp = string.IsNullOrWhiteSpace(whatsApp) ? null : whatsApp.Trim();
        if (phone is null && whatsApp is null) return null;
        if (phone is not null && (whatsApp is null || whatsApp == phone)) return phone;
        if (phone is null) return $"واتساب: {whatsApp}";
        return $"{phone} • واتساب: {whatsApp}";
    }

    private async Task OnBranchesChanged(IEnumerable<Guid> values)
    {
        _branchIds = values.ToHashSet();
        if (_branchIds.Count == 0) _branchIds = _branches.Select(b => b.Id).ToHashSet();
        await ReloadAsync();
    }

    private async Task OnStatusChanged(string? status)
    {
        _status = status;
        await ReloadAsync();
    }

    private async Task AddAsync() => await RunAsync(async () =>
    {
        if (_input.CustomerId == Guid.Empty || _dueDate is null)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        _busy = true;
        try
        {
            _input.DueAt = Fmt.At(_dueDate ?? Fmt.Today, TimeSpan.FromHours(10));
            await FollowUpApi.CreateAsync(Actor!, _input);

            // بعد التسجيل: تفريغ النموذج بالكامل إلى القيم الافتراضية.
            _input = new FollowUpInput { CustomerId = Guid.Empty };
            _dueDate = null;
            await ReloadAsync();
            ShowSuccess("common.saved");
        }
        finally { _busy = false; }
    });

    private async Task CompleteAsync(FollowUp followUp) => await RunAsync(async () =>
    {
        await FollowUpApi.CompleteAsync(Actor!, followUp.Id, followUp.Version);
        await ReloadAsync();
        ShowSuccess("common.saved");
    });

    /// <summary>بحث شامل عن عملاء بلا حجز/موعد/متابعة في فترة (بديل «توليد متابعات متأخرة»).</summary>
    private async Task FindIdleAsync()
    {
        var dialog = await Dialogs.ShowAsync<FindIdleCustomersDialog>(T.T("sales.idle_title"),
            new DialogParameters
            {
                ["Branches"] = _branches,
                ["DefaultBranchId"] = Actor?.CurrentBranchId
            }, new DialogOptions { MaxWidth = MaxWidth.ExtraLarge, FullWidth = true });

        if ((await dialog.Result) is { Canceled: false }) await ReloadAsync();
    }

    private async Task BookAsync(FollowUp followUp)
    {
        var dialog = await Dialogs.ShowAsync<CustomerSessionDialog>(T.T("sales.session_title"),
            new DialogParameters
            {
                ["Branches"] = _branches,
                ["DefaultBranchId"] = Actor?.CurrentBranchId,
                ["DefaultCustomerId"] = followUp.CustomerId,
                ["DefaultCustomerName"] = followUp.CustomerName
            });
        if ((await dialog.Result) is { Canceled: false })
        {
            await ReloadAsync();
            ShowSuccess("sales.session_saved");
        }
    }

    private async Task AddFollowUpAsync(FollowUp followUp)
    {
        var dialog = await Dialogs.ShowAsync<QuickFollowUpDialog>(T.T("sales.followup_add"),
            new DialogParameters
            {
                ["CustomerId"] = followUp.CustomerId,
                ["CustomerName"] = followUp.CustomerName,
                ["BookingId"] = followUp.BookingId
            });
        if ((await dialog.Result) is { Canceled: false })
        {
            await ReloadAsync();
            ShowSuccess("common.saved");
        }
    }
}
