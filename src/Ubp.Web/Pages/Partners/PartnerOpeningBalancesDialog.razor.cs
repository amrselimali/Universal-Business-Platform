using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Partners;

public partial class PartnerOpeningBalancesDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter, EditorRequired] public Partner Customer { get; set; } = default!;
    [Inject] private PartnerService Partners { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    private readonly List<Row> _rows = new();
    private decimal _oldTotal;
    private decimal _oldPaid;
    private bool _loading = true;
    private bool _busy;

    private decimal CurrentTotal => _rows.Sum(r => r.Total);
    private decimal CurrentPaid => _rows.Sum(r => r.PaidAmount);
    private decimal ValueDifference => CurrentTotal - _oldTotal;
    private decimal CashDifference => CurrentPaid - _oldPaid;

    /// <summary>
    /// عرض المبلغ/الفرق بكامل علاماته العشرية **دون أي تقريب** (خلية الفرق)،
    /// حتى يظهر الفرق الحقيقي مهما كان عدد الكسور في سعر الوحدة أو المسدد.
    /// </summary>
    private static string Money(decimal value) =>
        value.ToString("0.###############################",
            System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>صف قابل للتعديل أو مقفل بسبب استخدامه (تنفيذ/تحصيل/تحويل/تسوية).</summary>
    private sealed class Row
    {
        public Guid? BookingLineId { get; init; }
        public string? DocNo { get; init; }
        public string? ServiceCode { get; init; }
        public string? ServiceName { get; init; }
        public bool IsLocked { get; init; }
        public string? LockReasonKey { get; init; }
        public bool CanEditPaid { get; init; } = true;
        public bool CanEditQuantityPrice { get; init; }
        public decimal MinQuantity { get; init; }
        public decimal TransferredQty { get; init; }
        public decimal ReceiptsAmount { get; init; }
        public decimal MaxPaidAmount { get; init; }
        public ItemOption? Service { get; set; }
        public decimal Quantity { get; set; } = 1;
        public decimal UnitPrice { get; set; }
        private decimal _dueAmount;
        private bool _dueTouched;
        /// <summary>
        /// المبلغ المستحق على العميل يُدخل مباشرة؛ للبند القائم يبدأ بالمستحق الحالي،
        /// وللبند الجديد بالإجمالي كله قبل لمسه.
        /// </summary>
        public decimal DueAmount
        {
            get => _dueTouched ? _dueAmount : Total;
            set { _dueAmount = value; _dueTouched = true; }
        }
        public decimal Total => Math.Round(Quantity * UnitPrice, 2, MidpointRounding.AwayFromZero);
        /// <summary>المسدد الداخلي المشتق من المستحق، لا يظهر في الشاشة.</summary>
        public decimal PaidAmount =>
            PartnerOpeningBalanceRules.PaidFromDue(Quantity, UnitPrice, DueAmount);
        /// <summary>المنفذ غير المسدد المخفي المشتق من تجاوز المستحق، لا يظهر في الشاشة.</summary>
        public decimal ExecutedDueAmount =>
            PartnerOpeningBalanceRules.ExecutedDueFromDue(Quantity, UnitPrice, DueAmount);
        /// <summary>أدنى مستحق للبند المقفل: إجماليه ناقص أقصى مسدد مسموح (الإيصالات).</summary>
        public decimal MinDue => CanEditQuantityPrice
            ? ReceiptsAmount
            : IsLocked ? Math.Max(Total - MaxPaidAmount, 0) : 0;
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var actor = await UserContext.RequireAsync();
            var lines = await Partners.ListOpeningBalancesAsync(actor, PartnerKind.Customer,
                Customer.Id);
            foreach (var line in lines)
            {
                _rows.Add(new Row
                {
                    BookingLineId = line.BookingLineId, DocNo = line.DocNo,
                    ServiceCode = line.ServiceCode, ServiceName = line.ServiceName,
                    IsLocked = !line.IsEditable, LockReasonKey = line.LockReasonKey,
                    CanEditPaid = line.CanEditPaid, MaxPaidAmount = line.MaxPaidAmount,
                    CanEditQuantityPrice = line.CanEditQuantityPrice,
                    MinQuantity = line.MinQuantity, TransferredQty = line.TransferredQty,
                    ReceiptsAmount = line.ReceiptsAmount,
                    Service = new ItemOption
                    {
                        Id = line.ServiceId, Code = line.ServiceCode, NameAr = line.ServiceName,
                        ItemType = "SERVICE", DefaultPrice = line.UnitPrice
                    },
                    Quantity = line.Quantity, UnitPrice = line.UnitPrice,
                    DueAmount = Math.Max(Math.Round(line.Quantity * line.UnitPrice, 2,
                        MidpointRounding.AwayFromZero) + line.ExecutedDueAmount
                        - line.PaidAmount, 0)
                });
            }
            _oldTotal = lines.Sum(l => l.TotalAmount);
            _oldPaid = lines.Sum(l => l.PaidAmount);
        }
        catch (AppException ex)
        {
            Snackbar.Add(T.T(ex.Code), Severity.Error);
            MudDialog.Cancel();
        }
        finally { _loading = false; }
    }

    /// <summary>سطر جديد: المستحق مفتوح افتراضيًا ويساوي الإجمالي قبل لمسه.</summary>
    private void AddRow() => _rows.Add(new Row { Quantity = 1, CanEditPaid = true });

    private void RemoveRow(Row row)
    {
        if (row.IsLocked) return;
        _rows.Remove(row);
    }

    private void OnServiceChanged(Row row, ItemOption? service)
    {
        var previousId = row.Service?.Id;
        row.Service = service;
        if (service is not null && service.Id != previousId)
            row.UnitPrice = service.DefaultPrice;
    }

    private async Task<IEnumerable<ItemOption>> SearchServices(string? search, CancellationToken ct)
    {
        var actor = await UserContext.RequireAsync();
        return await Lookup.ServiceItemsAsync(actor, search, 100, ct: ct);
    }

    private string ServiceLabel(ItemOption? service) => service is null ? "" :
        T.Language == "en" && !string.IsNullOrWhiteSpace(service.NameEn)
            ? $"{service.Code} — {service.NameEn}"
            : $"{service.Code} — {service.NameAr}";

    private void Cancel() => MudDialog.Cancel();

    /// <summary>
    /// الحفظ يرسل البنود القابلة للتعديل والجديدة فقط؛ البنود المقفلة تبقى كما هي
    /// على الخادم. الحذف = عدم إرسال بند قابل للتعديل.
    /// </summary>
    private async Task SaveAsync()
    {
        var inputs = new List<PartnerOpeningBalanceEditLine>();
        var index = 0;
        // لو المستخدم لسه واقف في الخانة: القيم محدَّثة فورًا (Immediate) ولا حاجة لمزامنة إضافية.
        foreach (var row in _rows.Where(r => !r.IsLocked || r.CanEditPaid))
        {
            index++;
            var prefix = $"{T.T("partners.opening_balance_row")} {index}";
            if (row.Service is null)
            {
                Snackbar.Add($"{prefix}: {T.T("validation.required_fields")}", Severity.Warning);
                return;
            }
            if (row.CanEditQuantityPrice && row.Quantity < row.MinQuantity)
            {
                Snackbar.Add($"{prefix}: " + T.T("validation.opening_balance_quantity_below_used")
                    .Replace("{item}", row.ServiceName ?? "")
                    .Replace("{min}", row.MinQuantity.ToString("0.##")), Severity.Warning);
                return;
            }
            if (row.IsLocked)
            {
                // بند مستخدم: يُرسل المستحق فقط بحد أدنى تفرضه الإيصالات، وبلا سقف
                // إجمالي — التجاوز منفذ غير مسدد مخفي، مع تسامح الكسور ≤ 0.001.
                if (row.DueAmount < row.MinDue - PartnerOpeningBalanceRules.Tolerance)
                {
                    Snackbar.Add($"{prefix}: {T.T("validation.due_exceeds_total")}",
                        Severity.Warning);
                    return;
                }
            }
            else
            {
                var error = PartnerOpeningBalanceRules.ValidateDueLine(row.Quantity,
                    row.UnitPrice, row.DueAmount);
                if (error is not null)
                {
                    Snackbar.Add($"{prefix}: {T.T(error)}", Severity.Warning);
                    return;
                }
            }
            inputs.Add(new PartnerOpeningBalanceEditLine
            {
                BookingLineId = row.BookingLineId, ServiceId = row.Service.Id,
                Quantity = row.Quantity, UnitPrice = row.UnitPrice,
                PaidAmount = row.PaidAmount, ExecutedDueAmount = row.ExecutedDueAmount
            });
        }

        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var result = await Partners.UpdateOpeningBalancesAsync(actor, PartnerKind.Customer,
                Customer.Id, inputs);
            Snackbar.Add(T.T("opening_balances.saved", result.Added, result.Updated,
                result.Removed, result.ValueDifference, result.CashDifference), Severity.Success);
            MudDialog.Close(DialogResult.Ok(result));
        }
        catch (AppException ex) { Snackbar.Add(ErrorText.Of(T, ex), Severity.Error); }
        finally { _busy = false; }
    }
}
