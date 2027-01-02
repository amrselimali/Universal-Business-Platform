using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>
/// عرض/تحرير تقرير الشفت: كل الحفظ فوري عند الكتابة (ملاحظات وقراءات العدادات بلا أزرار حفظ)،
/// وعنوان عمود وحدات العدّاد من إعدادات الشركة، وزر تصدير PDF يفتح صفحة طباعة مستقلة — 0094.
/// </summary>
public partial class ShiftReportView : IDisposable
{
    [Parameter] public ShiftReport Report { get; set; } = new();
    /// <summary>وضع الإغلاق: النقد المعدود والملاحظات والقراءات قابلة للكتابة.</summary>
    [Parameter] public bool Editable { get; set; }
    /// <summary>وضع الطباعة/التصدير: كل الأجزاء مفتوحة لعرض البيانات بالكامل.</summary>
    [Parameter] public bool PrintMode { get; set; }

    [Inject] private TreasuryService Treasury { get; set; } = default!;
    [Inject] private SettingsService Settings { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private IDialogService Dialogs { get; set; } = default!;

    private bool _saving;
    private string? _meterUnitsLabel;
    private readonly Dictionary<string, (CancellationTokenSource Cts, Func<Task> Save)> _debounce = new();

    /// <summary>
    /// علامات Audit (0317): تظهر فقط لمن له صلاحيتها وفي أي شفت مغلق فعلياً
    /// — حتى بقيمة مراجعة قديمة (none) — مقفلة بعد اعتماد المراجعة،
    /// ولا تظهر في الشفت المفتوح ولا الطباعة.
    /// </summary>
    private bool ShowAudit => Report.CanAudit && !PrintMode &&
        ShiftReviewStatuses.IsAuditVisible(
            Report.Shift.Status, Report.Shift.ReviewStatus);
    private bool AuditEditable => ShiftReviewStatuses.IsAuditEditable(
        Report.Shift.Status, Report.Shift.ReviewStatus);

    /// <summary>رابط صفحة الطباعة/التصدير (اسم الملف الافتراضي = تاريخ الإقفال ومستخدم الإقفال).</summary>
    private string PrintUrl => $"/treasury/shifts/{Report.Shift.Id}/print";

    /// <summary>عنوان عمود وحدات العدّاد = الاسم المسجل في الإعدادات العامة.</summary>
    /// <summary>
    /// سطور فروق الشفت: فرق نقد كل خزينة وفرق عداد كل جهاز، كل فرق في
    /// سطر — لا تُعرض في التقرير نفسه، ويقرأها حوار الإغلاق فقط لعرضها
    /// رسالة تنبيهية عند ضغط زر الإغلاق يلزم تأكيدها قبل الإقفال
    /// (الفروق وحدها لا تمنع؛ أسباب الرفض حمراء). للشفت المفتوح بس:
    /// لا شيء للمقفلة/المعتمدة ولا في الطباعة/PDF.
    /// </summary>
    public IReadOnlyList<string> VarianceWarnings
    {
        get
        {
            if (PrintMode || !Report.Shift.IsOpen) return [];
            var warnings = new List<string>();
            foreach (var row in Report.CashCounts)
            {
                if (row.CountedCash is not { } counted) continue;
                var variance = Math.Round(counted - row.ExpectedCash, 2,
                    MidpointRounding.AwayFromZero);
                if (variance == 0) continue;
                warnings.Add(T.T("treasury.cash_variance_warning")
                    .Replace("{treasury}", row.TreasuryName)
                    .Replace("{expected}", row.ExpectedCash.ToString("N2"))
                    .Replace("{counted}", counted.ToString("N2"))
                    .Replace("{variance}", variance.ToString("N2")));
            }
            foreach (var row in Report.Meters)
            {
                if (row.Actual is not { } actual || row.Variance is not { } variance
                    || variance == 0) continue;
                warnings.Add(T.T("treasury.meter_variance_warning")
                    .Replace("{device}", $"{row.Code} — {row.NameAr}")
                    .Replace("{expected}", row.Closing.ToString("N2"))
                    .Replace("{actual}", actual.ToString("N2"))
                    .Replace("{variance}", variance.ToString("N2")));
            }
            return warnings;
        }
    }

    private string MeterUnitsLabel => string.IsNullOrWhiteSpace(_meterUnitsLabel)
        ? T.T("treasury.meter_units_default")
        : _meterUnitsLabel!;

    protected override async Task OnInitializedAsync()
    {
        var settings = await Settings.GetAsync();
        _meterUnitsLabel = settings.MeterUnitLabel;
    }

    /// <summary>
    /// ضبط ديناميكي لعروض أعمدة الجداول (ubpFitShiftReportTables في js/shift.js): بعد كل رسم
    /// — العمود بياخد عرضه من المحتوى/الهيدر والفراغ الزيادة بيتوزع بالتساوي، ونفس النسب
    /// بتتطبع في الطباعة/الـ PDF. الـ try/catch عشان الـ prerender على السيرفر مفيهوش JS.
    /// </summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try { await JS.InvokeVoidAsync("ubpFitShiftReportTables"); }
        catch (InvalidOperationException) { /* prerender: مفيش JS */ }
        catch (JSDisconnectedException) { /* السيرفر اتقفل */ }
    }

    public void Dispose()
    {
        foreach (var entry in _debounce.Values) entry.Cts.Cancel();
        _debounce.Clear();
    }

    /// <summary>تصدير PDF: حفظ أي تعديل معلّق أولاً ثم فتح صفحة الطباعة في تبويب جديد.</summary>
    private async Task ExportPdfAsync()
    {
        await FlushPendingAsync();
        await JS.InvokeVoidAsync("ubpOpenPrint", PrintUrl);
    }

    /// <summary>تنفيذ كل الحفظ المؤجل فوراً قبل الطباعة/التصدير.</summary>
    /// <summary>0348: ينفّذ الحفظ المؤجل فوراً قبل تأكيد الإقفال حتى لا تُرفض قيمة كُتبت للتو.</summary>
    public async Task FlushPendingAsync()
    {
        foreach (var entry in _debounce.Values.ToList())
        {
            if (!entry.Cts.IsCancellationRequested)
                await SaveNowAsync(entry.Cts, entry.Save);
            entry.Cts.Cancel();
        }
    }

    // ---------------- حفظ فوري (بلا أزرار حفظ) ----------------

    private void OnNotesChanged(string? value)
    {
        Report.Notes = value;
        if (!Editable) return;
        Debounce("notes", () => Treasury.SaveNotesAsync(
            _actor!, Report.Shift.Id, Report.Notes));
    }

    private void OnMeterChanged(ShiftMeterMovementRow row, decimal? value)
    {
        // 0348: لمس الخلية الفارغة بلا كتابة لا يخلق قراءة صفر؛ ومسح قراءة
        // مدخلة يُسجَّل صفراً صراحة كما كان.
        if (value is null && row.Actual is null) return;
        var entered = value ?? 0m;
        row.Actual = entered;
        if (!Editable) return;
        var assetId = row.AssetId;
        Debounce($"meter:{assetId}", () => Treasury.SetMeterReadingAsync(_actor!, assetId, entered));
    }

    /// <summary>النقد المعدود يُحفظ فور الكتابة حتى لا يضيع عند إعادة الفتح أو الطباعة — 0095.
    /// الحقل nullable: فاضي لما مفيش عدّ مدخَل والتلميح «مطلوب الإدخال» — 0348؛
    /// كتابة 0 أو مسح قيمة مدخلة بيتسجّلوا 0 صراحةً، ولمس الخلية الفارغة بلا
    /// كتابة لا يخلق صفراً، والقيمة اللي لم تُدخل تفضل null.</summary>
    private void OnCountedCashChanged(ShiftCashCount row, decimal? value)
    {
        if (value is null && row.CountedCash is null) return;
        var counted = value ?? 0m;
        row.CountedCash = counted;
        if (!Editable) return;
        var treasuryId = row.TreasuryId;
        Debounce($"cash:{treasuryId}", () => Treasury.SaveCountedCashAsync(
            _actor!, Report.Shift.Id, treasuryId, counted));
    }

    private ActorContext? _actor;

    /// <summary>تأخير بسيط ثم حفظ تلقائي؛ أي كتابة جديدة تُلغي الحفظ السابق لنفس الحقل.</summary>
    private void Debounce(string key, Func<Task> save)
    {
        if (_debounce.TryGetValue(key, out var previous))
        {
            previous.Cts.Cancel();
            previous.Cts.Dispose();
        }
        var cts = new CancellationTokenSource();
        _debounce[key] = (cts, save);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(700, cts.Token);
                await InvokeAsync(() => SaveNowAsync(cts, save));
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
    }

    private async Task SaveNowAsync(CancellationTokenSource cts, Func<Task> save)
    {
        if (cts.IsCancellationRequested || !Report.Shift.IsOpen) return;
        _actor ??= await UserContext.RequireAsync();
        _saving = true;
        StateHasChanged();
        try { await save(); }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally
        {
            _saving = false;
            StateHasChanged();
        }
    }

    private string TreasuryTypeText(string? type) => string.IsNullOrWhiteSpace(type)
        ? "—"
        : T.T("treasury.type_" + type);

    /// <summary>
    /// تسوية فرق عدّاد الجهاز من تقرير الشفت (0231): تفتح نافذة الموظف/الوحدات/سعر الوحدة وتُسجّل
    /// تسوية مربوطة بالشفت، ثم تُحدَّث بيانات التقرير (اسم الموظف والمبلغ وحالة القيد).
    /// </summary>
    private async Task AdjustMeterAsync(ShiftMeterMovementRow row)
    {
        _actor ??= await UserContext.RequireAsync();
        var dialog = await Dialogs.ShowAsync<ShiftMeterAdjustmentDialog>(
            T.T("treasury.meter_adjust_title"), new DialogParameters
            {
                ["ShiftId"] = Report.Shift.Id,
                ["AssetId"] = row.AssetId,
                ["AssetLabel"] = $"{row.Code} — {row.NameAr}",
                ["Difference"] = row.PhysicalVariance ?? 0m,
                ["DefaultUnitPrice"] = row.MeterUnitPrice,
                ["DefaultDate"] = Report.Shift.OpenedAt.ToLocalTime().Date
            }, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });

        var result = await dialog.Result;
        if (result is { Canceled: true }) return;
        try
        {
            Report = await Treasury.GetShiftReportAsync(_actor, Report.Shift.Id);
            Snackbar.Add(T.T("treasury.meter_adjust_saved"), Severity.Success);
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        StateHasChanged();
    }

    /// <summary>
    /// اسم الخزينة فقط (بلا كود) كما في جدول عدّ النقدية — 0220، وإلا نوع الخزينة
    /// للأسطر التي لا خزينة لها مثل فواتير البيع والتنفيذ.
    /// </summary>
    private string TreasuryLabel(string? code, string? name, string? type) =>
        string.IsNullOrWhiteSpace(name) ? TreasuryTypeText(type) : name!;

    /// <summary>حالة السداد كنص ملوّن بجوار سعر الوحدة (بنفس حجم خط سعر الوحدة) — 0281.</summary>
    private string PaymentStatusText(string? status) => T.T(
        status == ShiftPaymentStatuses.Unpaid ? "treasury.unpaid" : "treasury.paid");

    private static string PaymentStatusColorCss(string? status) =>
        status == ShiftPaymentStatuses.Unpaid
            ? "var(--mud-palette-error)"
            : "var(--mud-palette-success)";

    /// <summary>
    /// لون سطر التحصيلات/الإيرادات حسب مصدر الحركة: تحصيل أخضر فاتح، إيراد أزرق فاتح،
    /// علاج كهرماني فاتح. أي مصدر تاني (دفعة مقدمة، تسوية، جلسة هدية...) بلا لون.
    /// </summary>
    private string CollectionRowClass(ShiftCollectionRow row, int index)
    {
        var color = row.Source?.Contains("خدمة علاجية") == true ? "ubp-row-treatment"
            : row.Source?.Contains("تنفيذ خدمة محجوزة") == true
                || row.Source is "فاتورة بيع" or "خدمات محولة" ? "ubp-row-revenue"
            : row.Source == "تحصيل/قبض" ? "ubp-row-collect"
            : string.Empty;
        // خط أعرض تحت آخر سطر لكل عميلة حتى تنفصل حركاتها عن العميلة التالية.
        // الهوية برقم العميلة عند وجوده في السطرين، وإلا بالاسم المعروض.
        var lines = Report.Lines;
        var isCustomerEnd = index >= 0 && index < lines.Count - 1
            && !SameCustomer(row, lines[index + 1]);
        return isCustomerEnd
            ? (color.Length == 0 ? "ubp-row-customer-end" : color + " ubp-row-customer-end")
            : color;
    }

    private static bool SameCustomer(ShiftCollectionRow a, ShiftCollectionRow b) =>
        a.CustomerId is { } aId && b.CustomerId is { } bId
            ? aId == bId
            : string.Equals(a.CustomerName, b.CustomerName, StringComparison.Ordinal);

    private static Color SourceColor(string? source) => (source?.Contains("تنفيذ خدمة محجوزة") == true
            ? "تنفيذ خدمة محجوزة" : source) switch
    {
        "خدمة علاجية" => Color.Error,
        "جلسة هدية" => Color.Secondary,
        "خدمات محولة" => Color.Info,
        "تنفيذ خدمة محجوزة" => Color.Warning,
        "فاتورة بيع" => Color.Success,
        "تحصيل/قبض" => Color.Primary,
        "تسوية حساب وسيط" => Color.Dark,
        _ => Color.Default
    };

    /// <summary>
    /// لون مصدر الحركة كقيمة CSS — السطر الفرعي نص صغير عادي بلون المصدر بدل الشريحة
    /// (الشريحة كانت بتزوّد ارتفاع الصف). نفس خريطة SourceColor بس على متغيرات باليت MudBlazor.
    /// </summary>
    private static string SourceColorCss(string? source) => SourceColor(source) switch
    {
        Color.Error => "var(--mud-palette-error)",
        Color.Secondary => "var(--mud-palette-secondary)",
        Color.Info => "var(--mud-palette-info)",
        Color.Warning => "var(--mud-palette-warning)",
        Color.Success => "var(--mud-palette-success)",
        Color.Primary => "var(--mud-palette-primary)",
        Color.Dark => "var(--mud-palette-dark)",
        _ => "var(--mud-palette-text-secondary)"
    };

    private string StatusText(string status) => T.T(status switch
    {
        "draft" => "accounting.status_draft",
        "posted" => "accounting.status_posted",
        "cancelled" => "accounting.status_cancelled",
        "confirmed" => "sales.status_confirmed",
        "partially_delivered" => "sales.status_partial",
        "completed" => "sales.status_completed",
        "expired" => "sales.status_expired",
        "scheduled" => "sales.appointment_scheduled",
        "in_progress" => "sales.appointment_in_progress",
        "done" => "sales.appointment_done",
        "no_show" => "sales.appointment_no_show",
        _ => "accounting.status_" + status
    });
}
