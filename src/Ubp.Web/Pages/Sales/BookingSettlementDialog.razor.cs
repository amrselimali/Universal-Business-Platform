using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Web.Services;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// تسوية حساب عميل: يعرض الخدمات ذات الكمية المتبقية، ويحسب المستحق من سعر الوحدة
/// خارج العرض والكمية المستهلكة ناقص المسدد، ثم ينشئ إيصال تسوية مسودة وقيدًا مسودة.
/// </summary>
public partial class BookingSettlementDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter, EditorRequired] public Guid BranchId { get; set; }
    [Parameter, EditorRequired] public Guid CustomerId { get; set; }
    [Inject] private BookingSettlementService Settlements { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;
    [Inject] private BranchService Branches { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private IDialogService DialogService { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    private BookingSettlementSheet? _sheet;
    private IReadOnlyList<TreasuryModel> _treasuries = Array.Empty<TreasuryModel>();
    private IReadOnlyList<ItemOption> _services = Array.Empty<ItemOption>();
    private IReadOnlyList<Account> _accounts = Array.Empty<Account>();
    private Account? _account;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private Guid _targetBranchId;
    private Partner? _targetCustomer;
    private decimal _transferAdvanceAmount;
    private List<SettlementRow> _rows = new();
    private Guid _treasuryId;
    private Guid _cashTreasuryId;
    private string _settlementType = BookingSettlementTypes.Refund;
    private List<NewOfferRow> _newOffers = new();
    private string? _notes;
    private bool _deferDifference;
    private decimal _advanceUseAmount;
    private decimal _advanceRefundAmount;
    private Guid _advanceRefundTreasuryId;
    private bool _loading = true;
    private bool _busy;

    private bool CannotSettle => _busy || _loading ||
                                 _rows.Any(r => r.Selected && !r.QtyValid) ||
                                 (SelectedCount == 0 && _advanceUseAmount <= 0 &&
                                  !(_settlementType == BookingSettlementTypes.BranchTransfer &&
                                    _transferAdvanceAmount > 0)) ||
                                 (SelectedTotal == 0 && _advanceUseAmount <= 0 &&
                                  _settlementType != BookingSettlementTypes.BranchTransfer) ||
                                 (_settlementType == BookingSettlementTypes.BranchTransfer &&
                                  (_targetBranchId == Guid.Empty ||
                                   _targetBranchId == BranchId ||
                                   _targetCustomer is null ||
                                   _transferAdvanceAmount < 0 ||
                                   _transferAdvanceAmount >
                                       (_sheet?.UnallocatedAdvanceAmount ?? 0))) ||
            ((_settlementType == BookingSettlementTypes.UnallocatedAdvance ||
              _settlementType == BookingSettlementTypes.Account) &&
             SelectedTotal <= 0) ||
                                 (_settlementType == BookingSettlementTypes.Account &&
                                  _account is null) ||
                                 _advanceUseAmount < 0 || _advanceUseAmount > AdvanceUseMax ||
                                 (_settlementType == BookingSettlementTypes.Refund &&
                                  _treasuryId == Guid.Empty) ||
                                 (_settlementType == BookingSettlementTypes.NewBooking &&
                                  (_newOffers.Count == 0 || _newOffers.Any(o =>
                                      o.Service is null || o.Quantity <= 0 || o.UnitPrice < 0) ||
                                   (CashSettlement != 0 && !DeferActive &&
                                    _cashTreasuryId == Guid.Empty)));

    private int SelectedCount => _rows.Count(r => r.Selected);
    private decimal SelectedTotal => Math.Round(_rows.Where(r => r.Selected).Sum(r => r.Due), 2,
        MidpointRounding.AwayFromZero);
    private decimal NewServicesTotal => Math.Round(
        _newOffers.Sum(o => o.Quantity * o.UnitPrice), 2, MidpointRounding.AwayFromZero);
    /// <summary>أقصى استخدام من الدفعة غير المخصصة: فرق الخدمة الجديدة أو الرصيد أيهما أقل.</summary>
    private decimal AdvanceUseMax => _sheet is null ? 0
        : Math.Min(_sheet.UnallocatedAdvanceAmount,
            Math.Max(NewServicesTotal - SelectedTotal, 0));
    /// <summary>سطر تسوية الخزينة = المستحق + المستخدم من الدفعة − العروض الجديدة.</summary>
    private decimal CashSettlement => Math.Round(
        SelectedTotal + _advanceUseAmount - NewServicesTotal, 2,
        MidpointRounding.AwayFromZero);
    /// <summary>تأجيل الفرق فعّال فقط عند شراء خدمة أخرى أكبر من مستحق العميل.</summary>
    private bool DeferActive => _deferDifference &&
        _settlementType == BookingSettlementTypes.NewBooking && CashSettlement < 0;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var actor = await UserContext.RequireAsync();
            _sheet = await Settlements.GetSheetAsync(actor, BranchId, CustomerId);
            if (_sheet is not null)
            {
                _treasuries = await Settlements.ListTreasuriesAsync(actor, BranchId);
                _services = await Settlements.ListServicesAsync(actor);
                _accounts = await Lookup.PostableAccountsAsync(actor);
                _branches = await Branches.EntitledOptionsAsync(actor);
                _transferAdvanceAmount = _sheet.UnallocatedAdvanceAmount;
                _treasuryId = _treasuries.FirstOrDefault()?.Id ?? Guid.Empty;
                _cashTreasuryId = _treasuryId;
                _advanceRefundTreasuryId = _treasuryId;
                _newOffers = new List<NewOfferRow> { NewOffer() };
                _rows = _sheet.Lines.Select(line => new SettlementRow
                {
                    BookingId = line.BookingId, BookingLineId = line.BookingLineId,
                    BookingDate = line.BookingDate, ItemCode = line.ItemCode,
                    ItemName = line.ItemName, BookedQty = line.BookedQty,
                    ReservedQty = line.ReservedQty,
                    RefundableConsumedQty = line.RefundableConsumedQty,
                    ConsumedQty = line.ConsumedQty, RemainingQty = line.RemainingQty,
                    SettlementQty = line.RemainingQty,
                    ExecutedTransferredQty = line.ExecutedTransferredQty,
                    PriorSettledRefundAmount = line.PriorSettledRefundAmount,
                    ServiceValue = line.BookedQty * line.UnitPrice,
                    PaidAmount = line.PaidAmount, ExternalUnitPrice = line.UnitPrice
                }).ToList();
            }
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _loading = false; }
    }

    private void OnTreasuryChanged(Guid value) => _treasuryId = value;

    private void OnSettlementTypeChanged(string value)
    {
        _settlementType = value == BookingSettlementTypes.NewBooking
            ? BookingSettlementTypes.NewBooking
            : value == BookingSettlementTypes.UnallocatedAdvance
            ? BookingSettlementTypes.UnallocatedAdvance
            : value == BookingSettlementTypes.Account
            ? BookingSettlementTypes.Account
            : value == BookingSettlementTypes.BranchTransfer
            ? BookingSettlementTypes.BranchTransfer
            : BookingSettlementTypes.Refund;
        StateHasChanged();
    }

    private void OnNewItemChanged(NewOfferRow row, ItemOption? service)
    {
        row.Service = service;
        row.UnitPrice = service?.DefaultPrice ?? 0;
        StateHasChanged();
    }

    private Task<IEnumerable<ItemOption>> SearchServices(string? search,
        CancellationToken ct) =>
        Task.FromResult(_services.Where(s =>
            string.IsNullOrWhiteSpace(search) ||
            s.Code.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            s.NameAr.Contains(search, StringComparison.OrdinalIgnoreCase)));

    private void OnTargetBranchChanged(Guid value)
    {
        _targetBranchId = value;
        _targetCustomer = null;
        StateHasChanged();
    }

    private async Task<IEnumerable<Partner>> SearchTargetCustomers(string? search,
        CancellationToken ct)
    {
        if (_targetBranchId == Guid.Empty) return Array.Empty<Partner>();
        var actor = await UserContext.RequireAsync();
        return await Lookup.PartnersAsync(actor, PartnerKind.Customer, search, ct,
            _targetBranchId);
    }

    private static string CustomerLabel(Partner? customer)
    {
        if (customer is null) return "";
        var label = $"{customer.Code} — {customer.NameAr}";
        if (!string.IsNullOrWhiteSpace(customer.Phone)) label += $" — {customer.Phone}";
        return label;
    }

    private Task<IEnumerable<Account>> SearchAccounts(string? search,
        CancellationToken ct) =>
        Task.FromResult(_accounts.Where(a =>
            a.AccountType != AccountTypes.LiabilityPayable &&
            a.CostCenterPolicy != CostCenterPolicies.Required &&
            (string.IsNullOrWhiteSpace(search) ||
            a.Code.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            a.NameAr.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            (a.NameEn?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))));

    private static string AccountLabel(Account? account) =>
        account is null ? "" : $"{account.Code} — {account.NameAr}";

    private string TreasuryLabel(Guid id)
    {
        var treasury = _treasuries.FirstOrDefault(t => t.Id == id);
        return treasury is null ? "—" : treasury.NameAr;
    }

    private static string ServiceLabel(ItemOption? service) =>
        service is null ? "" : $"{service.Code} — {service.NameAr}";

    private NewOfferRow NewOffer() => new() { Quantity = 1 };

    private void AddOffer()
    {
        _newOffers.Add(NewOffer());
        StateHasChanged();
    }

    private void RemoveOffer(NewOfferRow row)
    {
        if (_newOffers.Count > 1) _newOffers.Remove(row);
        StateHasChanged();
    }

    private void Toggle(SettlementRow row, bool value)
    {
        row.Selected = value;
        StateHasChanged();
    }

    private void SetExternalPrice(SettlementRow row, decimal value)
    {
        row.ExternalUnitPrice = Math.Max(value, 0);
        StateHasChanged();
    }

    // كمية التسوية كما كتبها المستخدم بلا قصّ صامت؛ الخطأ يظهر ويمنع الحفظ.
    private void SetSettlementQty(SettlementRow row, decimal value)
    {
        row.SettlementQty = value;
        StateHasChanged();
    }

    private void Cancel() => MudDialog.Cancel();

    private async Task SettleAsync()
    {
        if (_busy || _sheet is null) return;
        if (_settlementType == BookingSettlementTypes.Refund && _treasuryId == Guid.Empty)
        {
            Snackbar.Add(T.T("validation.treasury_not_found"), Severity.Warning);
            return;
        }
        if (_settlementType == BookingSettlementTypes.Account && _account is null)
        {
            Snackbar.Add(T.T("validation.account_required"), Severity.Warning);
            return;
        }
        if (_settlementType == BookingSettlementTypes.NewBooking &&
            (_newOffers.Count == 0 || _newOffers.Any(o => o.Service is null ||
                                                          o.Quantity <= 0 || o.UnitPrice < 0)))
        {
            Snackbar.Add(T.T("settlement.select_service"), Severity.Warning);
            return;
        }
        var selected = _rows.Where(r => r.Selected).ToList();
        if (selected.Any(r => !r.QtyValid))
        {
            Snackbar.Add(T.T("validation.settlement_qty_invalid"), Severity.Warning);
            return;
        }
        if (_settlementType == BookingSettlementTypes.BranchTransfer &&
            (_targetBranchId == Guid.Empty || _targetCustomer is null))
        {
            Snackbar.Add(T.T("validation.branch_transfer_target_required"),
                Severity.Warning);
            return;
        }
        if ((selected.Count == 0 && _advanceUseAmount <= 0 &&
             !(_settlementType == BookingSettlementTypes.BranchTransfer &&
               _transferAdvanceAmount > 0)) ||
            (_settlementType != BookingSettlementTypes.NewBooking &&
             _settlementType != BookingSettlementTypes.BranchTransfer &&
             selected.Sum(r => r.Due) <= 0))
        {
            Snackbar.Add(T.T("validation.settlement_total_required"), Severity.Warning);
            return;
        }

        var confirmed = await DialogService.ShowMessageBoxAsync(T.T("settlement.settle"),
            T.T(_settlementType == BookingSettlementTypes.NewBooking
                ? "settlement.new_booking_confirm"
                : _settlementType == BookingSettlementTypes.UnallocatedAdvance
                ? "settlement.unallocated_advance_confirm"
                : _settlementType == BookingSettlementTypes.Account
                ? "settlement.account_confirm"
                : _settlementType == BookingSettlementTypes.BranchTransfer
                ? "settlement.branch_transfer_confirm" : "settlement.confirm"),
            yesText: T.T("settlement.settle"), cancelText: T.T("common.cancel"));
        if (confirmed != true) return;

        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var result = await Settlements.SettleAsync(actor, new BookingSettlementInput
            {
                BranchId = BranchId, CustomerId = CustomerId,
                TreasuryId = _settlementType == BookingSettlementTypes.Refund
                    ? _treasuryId
                    : _settlementType == BookingSettlementTypes.UnallocatedAdvance
                    || _settlementType == BookingSettlementTypes.Account
                    || _settlementType == BookingSettlementTypes.BranchTransfer
                    || DeferActive ? Guid.Empty : _cashTreasuryId,
                TargetBranchId = _settlementType ==
                    BookingSettlementTypes.BranchTransfer ? _targetBranchId : Guid.Empty,
                TargetCustomerId = _settlementType ==
                    BookingSettlementTypes.BranchTransfer
                    ? _targetCustomer?.Id ?? Guid.Empty : Guid.Empty,
                TransferUnallocatedAdvanceAmount = _settlementType ==
                    BookingSettlementTypes.BranchTransfer ? _transferAdvanceAmount : 0,
                AccountId = _settlementType == BookingSettlementTypes.Account
                    ? _account?.Id ?? Guid.Empty : Guid.Empty,
                DeferDifference = DeferActive,
                UnallocatedAdvanceUseAmount = _settlementType ==
                    BookingSettlementTypes.NewBooking ? _advanceUseAmount : 0,
                SettlementType = _settlementType,
                NewBookingLines = _settlementType == BookingSettlementTypes.NewBooking
                    ? _newOffers.Select(o => new NewBookingLineInput
                    {
                        ItemId = o.Service!.Id,
                        UnitId = o.Service.BaseUnitId,
                        Quantity = o.Quantity, UnitPrice = o.UnitPrice, Notes = o.Notes
                    }).ToList()
                    : new List<NewBookingLineInput>(),
                NewBookingNotes = _newOffers.FirstOrDefault()?.Notes,
                DocDate = DateTime.Today, Notes = _notes,
                Lines = selected.Select(row => new BookingSettlementLineInput
                {
                    BookingId = row.BookingId, BookingLineId = row.BookingLineId,
                    ExternalUnitPrice = row.ExternalUnitPrice,
                    SettlementQty = row.SettlementQty
                }).ToList()
            });
            Snackbar.Add(T.T(_settlementType == BookingSettlementTypes.NewBooking
                ? "settlement.new_booking_created"
                : _settlementType == BookingSettlementTypes.UnallocatedAdvance
                ? "settlement.unallocated_advance_created"
                : _settlementType == BookingSettlementTypes.Account
                ? "settlement.account_created"
                : _settlementType == BookingSettlementTypes.BranchTransfer
                ? "settlement.branch_transfer_created" : "settlement.created"),
                Severity.Success);
            MudDialog.Close(DialogResult.Ok(result));
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task RefundAdvanceAsync()
    {
        if (_busy || _sheet is null || _advanceRefundAmount <= 0 ||
            _advanceRefundTreasuryId == Guid.Empty) return;
        var confirmed = await DialogService.ShowMessageBoxAsync(
            T.T("settlement.unallocated_advance_refund"),
            T.T("settlement.unallocated_advance_refund_confirm"),
            yesText: T.T("settlement.unallocated_advance_refund"),
            cancelText: T.T("common.cancel"));
        if (confirmed != true) return;
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var result = await Settlements.RefundUnallocatedAdvanceAsync(actor,
                new UnallocatedAdvanceRefundInput
                {
                    BranchId = BranchId, CustomerId = CustomerId,
                    TreasuryId = _advanceRefundTreasuryId,
                    Amount = _advanceRefundAmount, DocDate = DateTime.Today,
                    Notes = _notes
                });
            _sheet.UnallocatedAdvanceAmount = result.RemainingBalance;
            _advanceRefundAmount = 0;
            _advanceUseAmount = Math.Min(_advanceUseAmount, AdvanceUseMax);
            Snackbar.Add(T.T("settlement.unallocated_advance_refunded"),
                Severity.Success);
            StateHasChanged();
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _busy = false; }
    }

    private sealed class NewOfferRow
    {
        public ItemOption? Service { get; set; }
        public decimal Quantity { get; set; } = 1;
        public decimal UnitPrice { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class SettlementRow
    {
        public Guid BookingId { get; set; }
        public Guid BookingLineId { get; set; }
        public DateTime BookingDate { get; set; }
        public string ItemCode { get; set; } = "";
        public string ItemName { get; set; } = "";
        public decimal BookedQty { get; set; }
        public decimal ReservedQty { get; set; }
        public decimal ConsumedQty { get; set; }
        public decimal RefundableConsumedQty { get; set; }
        public decimal RemainingQty { get; set; }
        public decimal SettlementQty { get; set; }
        public decimal ExecutedTransferredQty { get; set; }
        public decimal PriorSettledRefundAmount { get; set; }
        public bool QtyValid => SettlementQty >= 0 && SettlementQty <= RemainingQty &&
                                (SettlementQty > 0 || RemainingQty == 0);
        public decimal ServiceValue { get; set; }
        public decimal PaidAmount { get; set; }
        public decimal ExternalUnitPrice { get; set; }
        public bool Selected { get; set; }
        // مستحق كمية التسوية: نصيبها التناسبي من مجمع السطر (المسدد ناقص
        // المنفذ بسعر خارج العرض ناقص ما سُوّي سابقًا) — نفس حساب الخادم.
        public decimal Due => BookingSettlementMath.Share(
            BookingSettlementMath.Pool(PaidAmount, ExternalUnitPrice,
                ExecutedTransferredQty, PriorSettledRefundAmount),
            SettlementQty, RemainingQty);
    }
}
