using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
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
    private bool _canChargeEmployee;
    private bool _canChargeAccount;
    private bool _canUnallocatedAdvance;
    private bool _canUnallocatedAdvanceUse;
    private decimal _unallocatedAdvanceBalance;
    private decimal _unallocatedAdvanceUse;
    private bool _showUnallocatedAdvanceUse;
    private decimal? _unallocatedAdvanceOverride;
    /// <summary>الزيادة المكتوبة في سطور الحجوزات فوق متبقي كل حجز — تُضاف دفعة مقدمة غير مخصصة.</summary>
    private decimal RowExcessAdvance => Math.Round(_rows.Where(r => r.Selected)
        .Sum(r => Math.Max(Math.Round(r.Amount, 2, MidpointRounding.AwayFromZero)
                           - r.RemainingAmount, 0)), 2, MidpointRounding.AwayFromZero);
    private decimal ExcessAdvance => Math.Max(RowExcessAdvance, Math.Max(Math.Round(
        CollectedTotal + _unallocatedAdvanceUse - SelectedTotal, 2,
        MidpointRounding.AwayFromZero), 0));
    private decimal UnallocatedAdvance => _unallocatedAdvanceOverride ?? ExcessAdvance;

    /// <summary>لقطة الإيصال المحفوظ اللي بيعرضها وضع «تسجيل» — قبل أي مسح/إعادة تحميل.</summary>
    private sealed record SavedReceiptLine(string? BookingNo, string? Services, decimal TotalAmount);
    private sealed record SavedPaymentLine(string TreasuryName, decimal Total);

    private BookingCollectionResult? _saved;
    private List<SavedReceiptLine> _savedLines = new();
    private List<SavedPaymentLine> _savedPayments = new();
    private decimal _savedDue;
    private decimal _savedTax;
    private decimal _savedPaidBefore;
    private decimal _savedFee;
    private decimal _savedGrand;
    private decimal _savedRemaining;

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

    /// <summary>المخصص على الحجوزات فعلًا: مبلغ كل سطر بسقف متبقي حجزه، والزيادة دفعة مقدمة.</summary>
    private decimal SelectedTotal => Math.Round(_rows.Where(r => r.Selected)
        .Sum(r => Math.Min(Math.Round(r.Amount, 2, MidpointRounding.AwayFromZero),
            r.RemainingAmount)), 2, MidpointRounding.AwayFromZero);
    private decimal FeeTotal => Math.Round(_payments.Sum(p => p.Fee), 2,
        MidpointRounding.AwayFromZero);
    private decimal PaidTotal => Math.Round(_payments.Sum(p => p.Total), 2,
        MidpointRounding.AwayFromZero);
    private decimal CollectedTotal => Math.Round(_payments.Sum(p => p.Collected), 2,
        MidpointRounding.AwayFromZero);
    private decimal GrandTotal => Math.Round(CollectedTotal + FeeTotal, 2,
        MidpointRounding.AwayFromZero);
    private decimal RemainingOnServices => Math.Max(Math.Round(
        SelectedTotal - CollectedTotal - _unallocatedAdvanceUse, 2,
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
            // تحميل على موظف/حساب: صلاحيتان منفصلتان على شاشة نقطة البيع وحدها.
            _canChargeEmployee = await Permissions.HasAsync(actor,
                ScreenCodes.PosTerminal, ActionCodes.ChargeToEmployee);
            _canChargeAccount = await Permissions.HasAsync(actor,
                ScreenCodes.PosTerminal, ActionCodes.ChargeToAccount);
            _canUnallocatedAdvance = await Permissions.HasAsync(actor,
                ScreenCodes.PosTerminal, ActionCodes.UnallocatedAdvanceDeposit);
            _canUnallocatedAdvanceUse = await Permissions.HasAsync(actor,
                ScreenCodes.PosTerminal, ActionCodes.UnallocatedAdvanceUse);
            if (_canUnallocatedAdvanceUse)
                _unallocatedAdvanceBalance = await Collections
                    .UnallocatedAdvanceBalanceAsync(actor, BranchId, CustomerId);

            // بلا شفت مفتوح تُغلق النافذة برسالة واضحة بدلاً من التعليق بلا بيانات.
            if (!await Collections.HasOpenShiftAsync(actor, BranchId,
                    allowAdminWithoutShift: true))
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
        var old = row.Amount;
        row.Selected = value;
        row.Amount = value ? row.RemainingAmount : 0m;
        if (value && _payments.Count == 0) AddPayment();
        else AdjustPayments(row.Amount - old);
        _unallocatedAdvanceOverride = null;
        StateHasChanged();
    }

    /// <summary>
    /// مبلغ التحصيل المكتوب في سطر الحجز: بلا قصّ صامت عند المتبقي لمن معه صلاحية
    /// إيداع الدفعة المقدمة غير المخصصة — ما فوق المتبقي يظهر في خانة الزيادة قبل
    /// الحفظ، وسطور السداد تتزامن بمقدار التغيير فقط فيبقى التقسيم ممولًا.
    /// </summary>
    private void SetRowAmount(BookingCollectionRow row, decimal value)
    {
        var old = row.Amount;
        var amount = Math.Max(Math.Round(value, 2, MidpointRounding.AwayFromZero), 0m);
        if (!_canUnallocatedAdvance) amount = Math.Min(amount, row.RemainingAmount);
        row.Amount = amount;
        if (amount > 0) row.Selected = true;
        AdjustPayments(amount - old);
        _unallocatedAdvanceOverride = null;
        StateHasChanged();
    }

    /// <summary>مزامنة صافي سطور السداد بمقدار تغيير مبلغ سطر حجز، مع عمولة الخزينة.</summary>
    private void AdjustPayments(decimal deltaNet)
    {
        deltaNet = Math.Round(deltaNet, 2, MidpointRounding.AwayFromZero);
        if (deltaNet == 0) return;
        if (_payments.Count == 0)
        {
            var treasury = Treasuries.FirstOrDefault();
            if (treasury is null || deltaNet < 0) return;
            _payments.Add(new PayLine { TreasuryId = treasury.Id });
        }
        if (deltaNet > 0)
        {
            var line = _payments[^1];
            var percent = Treasuries.FirstOrDefault(t => t.Id == line.TreasuryId)
                ?.CollectionFeePercent ?? 0m;
            line.Total = Math.Round(line.Total
                + deltaNet * (100m + percent) / 100m, 2, MidpointRounding.AwayFromZero);
            line.Fee = FeeFor(line.TreasuryId, line.Total);
            return;
        }
        var remaining = -deltaNet;
        for (var i = _payments.Count - 1; i >= 0 && remaining > 0; i--)
        {
            var line = _payments[i];
            var take = Math.Min(line.Collected, remaining);
            if (take <= 0) continue;
            var percent = Treasuries.FirstOrDefault(t => t.Id == line.TreasuryId)
                ?.CollectionFeePercent ?? 0m;
            line.Total = Math.Max(Math.Round(line.Total
                - take * (100m + percent) / 100m, 2, MidpointRounding.AwayFromZero), 0m);
            line.Fee = FeeFor(line.TreasuryId, line.Total);
            remaining = Math.Round(remaining - take, 2, MidpointRounding.AwayFromZero);
        }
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

    /// <summary>لون زر الخزينة حسب نوعها — نفس فكرة ألوان طرق السداد في الفاتورة.</summary>
    private static Color TreasuryColor(string treasuryType) => treasuryType switch
    {
        TreasuryTypes.Cash => Color.Success,
        TreasuryTypes.Bank => Color.Info,
        TreasuryTypes.Wallet => Color.Warning,
        _ => Color.Primary
    };

    private void AddPayment()
    {
        var treasury = Treasuries.FirstOrDefault();
        if (treasury is null) return;
        AddPaymentFor(treasury);
    }

    /// <summary>سطر سداد من زر الخزينة اللي اتضغط: نفس حساب AddPayment() بالظبط بس بخزينة الزر.</summary>
    private void AddPaymentFor(TreasuryModel treasury)
    {
        var remaining = Math.Max(SelectedTotal - _unallocatedAdvanceUse
            - _payments.Sum(p => p.Collected), 0);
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
        var allowedNet = Math.Round(SelectedTotal - _unallocatedAdvanceUse - otherNet, 2,
            MidpointRounding.AwayFromZero);
        if (allowedNet <= 0) return 0m;
        return Math.Round(allowedNet * (100m + percent) / 100m, 2,
            MidpointRounding.AwayFromZero);
    }

    private void SetTotal(PayLine line, decimal total)
    {
        // بلا صلاحية إيداع يبقى الحد الأقصى عند المتبقي؛ وبها تظهر الزيادة
        // صراحةً في خانة الدفعة المقدمة غير المخصصة قبل الحفظ — 0358.
        line.Total = _canUnallocatedAdvance
            ? Math.Max(total, 0m)
            : Math.Clamp(total, 0m, MaxGrossFor(line));
        line.Fee = FeeFor(line.TreasuryId, line.Total);
        _unallocatedAdvanceOverride = null;
        StateHasChanged();
    }

    private void Cancel() => MudDialog.Cancel();

    /// <summary>المحصل أكبر من إجمالي الخدمات المحددة: مرفوض من الخادم ويُنبَّه عليه قبل الحفظ.</summary>
    private bool CollectedExceedsSelected =>
        CollectedTotal + _unallocatedAdvanceUse > SelectedTotal + UnallocatedAdvance;

    /// <summary>الزيادة المعروضة أكبر مما مولته سطور السداد فوق المخصص على الحجوزات.</summary>
    private bool AdvanceUnfunded => UnallocatedAdvance > Math.Max(
        CollectedTotal + _unallocatedAdvanceUse - SelectedTotal, 0) + 0.005m;

    private bool CannotSave => _busy || _loading || SelectedTotal <= 0 ||
                               (CollectedTotal <= 0 && _unallocatedAdvanceUse <= 0) ||
                               _unallocatedAdvanceUse > _unallocatedAdvanceBalance ||
                               CollectedExceedsSelected || AdvanceUnfunded;

    private void AddUnallocatedAdvanceUse()
    {
        _showUnallocatedAdvanceUse = true;
        _unallocatedAdvanceUse = Math.Min(_unallocatedAdvanceBalance,
            Math.Max(SelectedTotal - CollectedTotal, 0));
        _unallocatedAdvanceOverride = null;
        StateHasChanged();
    }

    private Task DraftAsync() => SaveAsync(draftOnly: true, closeAfter: false);
    private Task CompleteAsync() => SaveAsync(draftOnly: false, closeAfter: true);
    private Task WhatsAppAsync() => SaveAsync(draftOnly: false, closeAfter: true);

    private async Task SaveAsync(bool draftOnly = false, bool closeAfter = true)
    {
        var lines = _rows.Where(r => r.Selected && r.Amount > 0)
            .Select(r => new BookingCollectionLineInput
            {
                BookingId = r.BookingId, Kind = r.Kind,
                Amount = Math.Min(r.Amount, r.RemainingAmount)
            })
            .Where(l => l.Amount > 0)
            .ToList();
        var payments = _payments.Where(p => p.Total > 0).Select(p => new PosPaymentInput
        {
            TreasuryId = p.TreasuryId, TreasuryMethodId = Guid.Empty, Amount = p.Total
        }).ToList();
        if (lines.Count == 0 || (payments.Count == 0 && _unallocatedAdvanceUse <= 0))
            return;

        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var result = await Collections.CollectAsync(actor, new BookingCollectionInput
            {
                BranchId = BranchId, CustomerId = CustomerId, DocDate = DateTime.Today,
                Lines = lines, Payments = payments, DraftOnly = draftOnly,
                UnallocatedAdvanceAmount = UnallocatedAdvance,
                UnallocatedAdvanceUseAmount = _unallocatedAdvanceUse
            });
            Snackbar.Add(T.T(draftOnly ? "common.saved" : "pos.collected") +
                         (result.VoucherNo is null ? "" : $" — {result.VoucherNo}"),
                Severity.Success);
            if (closeAfter) MudDialog.Close(DialogResult.Ok(result));
            else
            {
                // «تسجيل»: بدل إعادة تحميل الصفوف، لقطة للبيانات المحفوظة والنافذة
                // بتتحول لحالة «إيصال محفوظ» للطباعة أو إرسال واتساب.
                _savedLines = _rows.Where(r => r.Selected)
                    .Select(r => new SavedReceiptLine(r.BookingNo, r.Services,
                        r.TotalAmount)).ToList();
                _savedPayments = _payments.Where(p => p.Total > 0)
                    .Select(p => new SavedPaymentLine(TreasuryName(p.TreasuryId),
                        p.Total)).ToList();
                if (_unallocatedAdvanceUse > 0)
                    _savedPayments.Add(new SavedPaymentLine(
                        T.T("pos.unallocated_advance"), _unallocatedAdvanceUse));
                // المستحق الفعال قبل التحصيل: المتبقي الموحد + المدفوع الصافي،
                // حتى لا يدخل المحوَّل صادرًا أو المسوّى في إجمالي الإيصال — 0315.
                _savedDue = Math.Round(SelectedRemainingBefore + SelectedPaidBefore, 2,
                    MidpointRounding.AwayFromZero);
                _savedTax = 0m;
                _savedPaidBefore = SelectedPaidBefore;
                _savedFee = FeeTotal;
                _savedGrand = Math.Round(_savedDue - _savedPaidBefore + _savedFee, 2,
                    MidpointRounding.AwayFromZero);
                _savedRemaining = Math.Max(Math.Round(
                    _savedGrand - PaidTotal - _unallocatedAdvanceUse, 2,
                    MidpointRounding.AwayFromZero), 0);
                _saved = result;
                StateHasChanged();
            }
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        finally { _busy = false; }
    }

    /// <summary>طباعة الإيصال المحفوظ — نفس ubpPrint بتاع شاشة الفاتورة ونافذة العرض.</summary>
    private async Task PrintSavedAsync() => await JS.InvokeVoidAsync("ubpPrint");

    /// <summary>إرسال الإيصال المحفوظ واتساب — نفس Pos.SendReceiptWhatsAppAsync بتاع الفاتورة.</summary>
    private async Task SendSavedWhatsAppAsync()
    {
        if (_saved is null || _saved.VoucherId == Guid.Empty) return;
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var sent = await Pos.SendReceiptWhatsAppAsync(actor, _saved.VoucherId);
            Snackbar.Add(T.T(sent ? "pos.whatsapp_queued" : "pos.whatsapp_unavailable"),
                sent ? Severity.Success : Severity.Warning);
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        finally { _busy = false; }
    }

    /// <summary>إغلاق النافذة من حالة الإيصال المحفوظ بنتيجة الحفظ — فتتحدث شاشة الفاتورة.</summary>
    private void CloseSaved() => MudDialog.Close(DialogResult.Ok(_saved));
}
