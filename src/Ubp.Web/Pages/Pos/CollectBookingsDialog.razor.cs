using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Pos;

public partial class CollectBookingsDialog
{
    private sealed class PayLine
    {
        public Guid TreasuryId { get; set; }
        public decimal Total { get; set; }
        public decimal Fee { get; set; }
        public decimal Collected => Math.Max(Total - Fee, 0);
    }

    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public Guid BranchId { get; set; }
    [Parameter] public Guid CustomerId { get; set; }
    [Parameter] public string? CustomerName { get; set; }
    [Parameter] public IReadOnlyList<TreasuryModel> Treasuries { get; set; } =
        Array.Empty<TreasuryModel>();

    private List<BookingCollectionRow> _rows = new();
    private List<PayLine> _payments = new();
    private bool _loading = true;
    private bool _busy;
    private bool _canDraft;
    private bool _canWhatsApp;
    private bool _canComplete;

    /// <summary>مجموع «المسدد سابقًا» للحجوزات المعلَّمة — 0095.</summary>
    private decimal SelectedPaidBefore => Math.Round(_rows.Where(r => r.Selected)
        .Sum(r => r.PaidAmount), 2, MidpointRounding.AwayFromZero);

    /// <summary>إجمالي القيمة المستحقة = مجموع القيم الأصلية للحجوزات المعلَّمة — 0095.</summary>
    private decimal SelectedBookingTotal => Math.Round(_rows.Where(r => r.Selected)
        .Sum(r => r.TotalAmount), 2, MidpointRounding.AwayFromZero);

    /// <summary>مجموع المتبقي قبل التحصيل للحجوزات المعلَّمة — 0095.</summary>
    private decimal SelectedRemainingBefore => Math.Round(_rows.Where(r => r.Selected)
        .Sum(r => r.RemainingAmount), 2, MidpointRounding.AwayFromZero);

    /// <summary>اسم الخزينة لعرضه بجانب المبلغ المحصل — 0095.</summary>
    private string TreasuryName(Guid treasuryId) => Treasuries
        .FirstOrDefault(t => t.Id == treasuryId)?.NameAr ?? "—";

    private decimal SelectedTotal => Math.Round(_rows.Where(r => r.Selected)
        .Sum(r => Math.Round(r.Amount, 2, MidpointRounding.AwayFromZero)), 2,
        MidpointRounding.AwayFromZero);
    private decimal FeeTotal => Math.Round(_payments.Sum(p => p.Fee), 2,
        MidpointRounding.AwayFromZero);
    private decimal PaidTotal => Math.Round(_payments.Sum(p => p.Total), 2,
        MidpointRounding.AwayFromZero);
    private decimal CollectedTotal => Math.Round(_payments.Sum(p => p.Collected), 2,
        MidpointRounding.AwayFromZero);
    private decimal GrandTotal => Math.Round(CollectedTotal + FeeTotal, 2,
        MidpointRounding.AwayFromZero);
    private decimal RemainingOnServices => Math.Max(Math.Round(SelectedTotal - CollectedTotal, 2,
        MidpointRounding.AwayFromZero), 0);

    private async Task ReloadRowsAsync(ActorContext actor)
    {
        _rows = (await Collections.ListOutstandingAsync(actor, BranchId, CustomerId)).ToList();
        _payments.Clear();
        AddPayment();
        StateHasChanged();
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var actor = await UserContext.GetAsync();
            if (actor is null) { MudDialog.Cancel(); return; }

            // صلاحيات أزرار النافذة: تسجيل / حفظ واتساب / اتمام.
            // كل أزرار التحصيل مشروطة أيضاً بصلاحية «تحصيل الخدمات المحجوزة» (COLLECT) — 0095.
            var canCollect = await Permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.Collect);
            _canDraft = canCollect && await Permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.SaveDraft);
            _canWhatsApp = canCollect && await Permissions.HasAsync(actor,
                ScreenCodes.PosTerminal, ActionCodes.SendWhatsApp);
            _canComplete = canCollect && await Permissions.HasAsync(actor,
                ScreenCodes.PosTerminal, ActionCodes.CompleteCollection);

            // بلا شفت مفتوح تُغلق النافذة برسالة واضحة بدلاً من التعليق بلا بيانات.
            if (!await Collections.HasOpenShiftAsync(actor, BranchId))
            {
                Snackbar.Add(T.T("pos.open_shift_first"), Severity.Warning);
                MudDialog.Cancel();
                return;
            }

            _rows = (await Collections.ListOutstandingAsync(actor, BranchId, CustomerId))
                .ToList();
        }
        catch (AppException ex)
        {
            Snackbar.Add(T.T(ex.Code), Severity.Error);
            MudDialog.Cancel();
        }
        finally
        {
            _loading = false;
            StateHasChanged();
        }
    }

    private void Toggle(BookingCollectionRow row, bool value)
    {
        row.Selected = value;
        row.Amount = value ? row.RemainingAmount : 0m;
        if (value && _payments.Count == 0) AddPayment();
        StateHasChanged();
    }

    /// <summary>
    /// عمولة الوسيلة محسوبة من «إجمالي المدفوع بالطريقة» (العمولة داخلة فيه) بنفس معادلة الخادم
    /// <see cref="TreasuryFeeRules.CollectionFee"/>؛ وإلا اختلف المبلغ المحصل المعروض عن المُخصَّص
    /// فعليًا وظهر خطأ «المبلغ المحصل أكبر من إجمالي الخدمات المحددة» — 0095.
    /// </summary>
    private decimal FeeFor(Guid treasuryId, decimal grossTotal)
    {
        var treasury = Treasuries.FirstOrDefault(t => t.Id == treasuryId);
        return treasury is null ? 0m
            : TreasuryFeeRules.CollectionFee(grossTotal, treasury.CollectionFeePercent);
    }

    private void AddPayment()
    {
        var treasury = Treasuries.FirstOrDefault();
        if (treasury is null) return;
        var remaining = Math.Max(SelectedTotal - _payments.Sum(p => p.Collected), 0);
        // العمولة تُحسب على الصافي ثم تُضاف لإجمالي المدفوع، فيعود الخادم بنفس الصافي تمامًا.
        var fee = Math.Round(remaining * treasury.CollectionFeePercent / 100m, 2,
            MidpointRounding.AwayFromZero);
        _payments.Add(new PayLine
        {
            TreasuryId = treasury.Id,
            Total = Math.Round(remaining + fee, 2, MidpointRounding.AwayFromZero), Fee = fee
        });
        StateHasChanged();
    }

    /// <summary>
    /// أقصى «إجمالي مدفوع بالطريقة» مسموح لهذا السطر: يكفي لتسديد المتبقي على الخدمات المحددة
    /// بعد خصم سطور السداد الأخرى (الصافي × (100 + النسبة) ÷ 100)، فلا يمكن إدخال مبلغ يجعل
    /// المحصل أكبر من إجمالي الخدمات المحددة — 0095.
    /// </summary>
    private decimal MaxGrossFor(PayLine line)
    {
        var percent = Treasuries.FirstOrDefault(t => t.Id == line.TreasuryId)
            ?.CollectionFeePercent ?? 0m;
        var otherNet = Math.Round(_payments.Where(p => !ReferenceEquals(p, line))
            .Sum(p => p.Collected), 2, MidpointRounding.AwayFromZero);
        var allowedNet = Math.Round(SelectedTotal - otherNet, 2, MidpointRounding.AwayFromZero);
        if (allowedNet <= 0) return 0m;
        return Math.Round(allowedNet * (100m + percent) / 100m, 2,
            MidpointRounding.AwayFromZero);
    }

    private void PickTreasury(PayLine line, Guid treasuryId)
    {
        line.TreasuryId = treasuryId;
        line.Total = Math.Min(Math.Max(line.Total, 0), MaxGrossFor(line));
        line.Fee = FeeFor(treasuryId, line.Total);
        StateHasChanged();
    }

    private void SetTotal(PayLine line, decimal total)
    {
        // الحد الأقصى يمنع كتابة إجمالي مدفوع يجعل المحصل يتجاوز المتبقي على الخدمات المحددة.
        line.Total = Math.Clamp(total, 0m, MaxGrossFor(line));
        line.Fee = FeeFor(line.TreasuryId, line.Total);
        StateHasChanged();
    }

    private void Cancel() => MudDialog.Cancel();

    /// <summary>المحصل أكبر من إجمالي الخدمات المحددة: مرفوض من الخادم ويُنبَّه عليه قبل الحفظ.</summary>
    private bool CollectedExceedsSelected => CollectedTotal > SelectedTotal;

    private bool CannotSave => _busy || _loading || SelectedTotal <= 0 || CollectedTotal <= 0 ||
                               CollectedExceedsSelected;

    private Task DraftAsync() => SaveAsync(draftOnly: true, closeAfter: false);
    private Task CompleteAsync() => SaveAsync(draftOnly: false, closeAfter: true);
    private Task WhatsAppAsync() => SaveAsync(draftOnly: false, closeAfter: true);

    private async Task SaveAsync(bool draftOnly = false, bool closeAfter = true)
    {
        var lines = _rows.Where(r => r.Selected && r.Amount > 0)
            .Select(r => new BookingCollectionLineInput
            { BookingId = r.BookingId, Kind = r.Kind, Amount = r.Amount })
            .ToList();
        var payments = _payments.Where(p => p.Total > 0).Select(p => new PosPaymentInput
        {
            TreasuryId = p.TreasuryId, TreasuryMethodId = Guid.Empty, Amount = p.Total
        }).ToList();
        if (lines.Count == 0 || payments.Count == 0) return;

        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var result = await Collections.CollectAsync(actor, new BookingCollectionInput
            {
                BranchId = BranchId, CustomerId = CustomerId, DocDate = DateTime.Today,
                Lines = lines, Payments = payments, DraftOnly = draftOnly
            });
            Snackbar.Add(T.T(draftOnly ? "common.saved" : "pos.collected") +
                         (result.VoucherNo is null ? "" : $" — {result.VoucherNo}"),
                Severity.Success);
            if (closeAfter) MudDialog.Close(DialogResult.Ok(result));
            else await ReloadRowsAsync(actor);
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        finally { _busy = false; }
    }
}
