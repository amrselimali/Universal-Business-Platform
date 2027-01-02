using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Sales;

/// <summary>كود مكوّن Bookings — مفصول عن الوسم (تقسيم سقف 300 سطر، لا تغيير سلوك).</summary>
public partial class Bookings
{
    private MudTable<Booking> _table = default!;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private HashSet<Guid> _branchIds = new();
    private string? _search;
    // فلتر الحالة: 3 خيارات فقط (مسودة/مؤكد/ملغى) والافتراضي مسودة + مؤكد.
    private HashSet<string> _statuses = new()
    {
        BookingStatuses.Draft, BookingStatuses.Confirmed
    };
    // شاشة الحجوزات = مواعيد عملاء فقط، منفصلة تماماً عن حجوزات الخدمات للتنفيذ.
    private DateTime? _from;
    private DateTime? _to;

    protected override string ScreenCode => ScreenCodes.SalesBookings;

    protected override async Task OnLoadAsync()
    {
        // توقيت الإعدادات لا السيرفر (الحاوية UTC) وإلا اختلف يوم الفلتر حول منتصف الليل.
        _from ??= Fmt.Today;
        _to ??= Fmt.Today;
        _branches = await Branches.OptionsAsync(Actor!);
        // الافتراضي = كل فروع المستخدم (حد أدنى فرع واحد كما يفرضه الخادم).
        _branchIds = _branches.Select(b => b.Id).ToHashSet();
        await LoadAddOptionsAsync();
    }

    private async Task<TableData<Booking>> LoadServerData(TableState state, CancellationToken ct)
    {
        var result = await BookingApi.ListAsync(Actor!, new BookingFilter
        {
            BranchIds = _branchIds.ToList(), Statuses = _statuses.ToList(), AppointmentOnly = true,
            // الأرصدة الافتتاحية حجوزات خدمات وليست مواعيد: لا تظهر في شاشة حجز موعد.
            ExcludeOpeningBalances = true,
            Search = _search, From = _from, To = _to
        }, new PageRequest { Page = state.Page + 1, PageSize = 25 }, ct);
        return new TableData<Booking> { Items = result.Items, TotalItems = result.Total };
    }

    /// <summary>تصدير المعروض بعد الفلاتر (مواعيد العملاء) إلى PDF — 0095.</summary>
    private async Task ExportPdfAsync()
    {
        var branches = string.Join(",", _branchIds);
        var statuses = string.Join(",", _statuses);
        var from = (_from ?? Fmt.Today).ToString("yyyy-MM-dd");
        var to = (_to ?? Fmt.Today).ToString("yyyy-MM-dd");
        var url = $"/sales/bookings/print?branches={branches}&statuses={statuses}" +
                  $"&from={from}&to={to}" +
                  (string.IsNullOrWhiteSpace(_search) ? "" : $"&search={Uri.EscapeDataString(_search)}");
        await JS.InvokeVoidAsync("ubpOpenPrint", url);
    }

    private string BranchLabel(Guid id) =>
        _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    // عرض فلتر الحالة مترجمًا بدل draft/confirmed الخام.
    private string StatusLabel(string status) => T.T("sales.status_" + StatusKey(status));

    private Task OnBranchesChanged(IEnumerable<Guid> values)
    {
        _branchIds = values.ToHashSet();
        // حد أدنى فرع واحد: إن أُلغيت كلها نُعيد كل فروع المستخدم (لا صفحة بلا فلتر).
        if (_branchIds.Count == 0) _branchIds = _branches.Select(b => b.Id).ToHashSet();
        return _table.ReloadServerData();
    }
    private Task OnSearchAsync(string? value) { _search = value; return _table.ReloadServerData(); }

    private Task OnStatusesChanged(IEnumerable<string> values)
    {
        _statuses = values.ToHashSet();
        return _table.ReloadServerData();
    }

    private Task OnFromChanged(DateTime? value) { _from = value; return _table.ReloadServerData(); }
    private Task OnToChanged(DateTime? value) { _to = value; return _table.ReloadServerData(); }

    private static Color StatusColor(string status) => status switch
    {
        BookingStatuses.Completed => Color.Success,
        BookingStatuses.Cancelled => Color.Error,
        BookingStatuses.Confirmed or BookingStatuses.PartiallyDelivered => Color.Info,
        _ => Color.Warning
    };

    private static string StatusKey(string status) => status switch
    {
        BookingStatuses.Confirmed => "confirmed",
        BookingStatuses.PartiallyDelivered => "partial",
        BookingStatuses.Completed => "completed",
        BookingStatuses.Cancelled => "cancelled",
        _ => "draft"
    };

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

    private async Task ConfirmAsync(Booking booking) => await RunAsync(async () =>
    {
        await BookingApi.ConfirmAsync(Actor!, booking.Id);
        await _table.ReloadServerData();
        ShowSuccess("sales.confirmed");
    });

    /// <summary>تعديل حجز موعد مسودة: التاريخ/الوقت/الموظف/الملاحظات، بلا صنف.</summary>
    private async Task EditAsync(Booking booking)
    {
        var dialog = await Dialogs.ShowAsync<BookingDialog>("تعديل الحجز",
            new DialogParameters { ["Branches"] = _branches, ["Model"] = booking });
        if ((await dialog.Result) is { Canceled: false })
        {
            await _table.ReloadServerData();
            ShowSuccess("common.saved");
        }
    }

    private async Task AssignAsync(Booking booking)
    {
        var dialog = await Dialogs.ShowAsync<AssignBookingDialog>(T.T("sales.assign_responsible"),
            new DialogParameters { ["Booking"] = booking });
        if ((await dialog.Result) is { Canceled: false })
        {
            await _table.ReloadServerData();
            ShowSuccess("common.saved");
        }
    }

    /// <summary>تصحيح سعر بند خدمة محجوزة بقيد تسوية مستقل (يعمل بعد اعتماد المراجعة) — 0237.</summary>
    private async Task AdjustPriceAsync(Booking booking)
    {
        var dialog = await Dialogs.ShowAsync<BookingPriceAdjustDialog>(
            T.T("booking.price_adjust.title"),
            new DialogParameters { ["BookingId"] = booking.Id },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if ((await dialog.Result) is { Canceled: false })
        {
            await _table.ReloadServerData();
            ShowSuccess("booking.price_adjust.done");
        }
    }

    /// <summary>حجز موعد جديد من سطر قائم: نفس العميلة والفرع والدكتور والمنطقة معبأة،
    /// والتاريخ اليوم والوقت كما في الأصلي قابلًا للتعديل؛ موعد مسودة مستقل والأصلي لا يُمس.</summary>
    private async Task NewBookingAsync(Booking booking)
    {
        var dialog = await Dialogs.ShowAsync<BookingDialog>(T.T("sales.new_booking"),
            new DialogParameters { ["Branches"] = _branches, ["Prefill"] = booking });
        if ((await dialog.Result) is { Canceled: false })
        {
            await _table.ReloadServerData();
            ShowSuccess("common.saved");
        }
    }

    /// <summary>تسجيل متابعة لعميلة السطر مرتبطة بهذا الحجز، بصلاحية إضافة المتابعات.</summary>
    private async Task AddFollowUpAsync(Booking booking)
    {
        var dialog = await Dialogs.ShowAsync<QuickFollowUpDialog>(T.T("sales.followup_add"),
            new DialogParameters
            {
                ["CustomerId"] = booking.CustomerId,
                ["CustomerName"] = booking.CustomerName,
                ["BookingId"] = booking.Id,
                ["DefaultDate"] = Fmt.Today
            });
        if ((await dialog.Result) is { Canceled: false })
            ShowSuccess("common.saved");
    }

    private async Task CancelAsync(Booking booking)
    {
        var dialog = await Dialogs.ShowAsync<CancelBookingDialog>(T.T("sales.cancel_booking"),
            new DialogParameters { ["Booking"] = booking });
        if ((await dialog.Result) is { Canceled: false })
        {
            await _table.ReloadServerData();
            ShowSuccess("common.deleted");
        }
    }
}
