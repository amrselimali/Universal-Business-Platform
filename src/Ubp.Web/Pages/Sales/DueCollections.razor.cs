using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// شاشة «تحصيلات مستحقة» — عرض للخدمات المنفذة ولم تُسدد كلياً أو جزئياً،
/// بفلاتر الفرع وتاريخ تنفيذ الجلسة والعميل، وبخياري العرض (لكل جلسة/مجمّع
/// لكل خدمة محجوزة) ومعيار الظهور (المنفذ أكبر من المدفوع/أي متبقي مستحق)،
/// مع زراري «تحميل على موظف/على حساب» (0283) بصلاحيتيهما عند وجود مستحق منفذ.
/// </summary>
public partial class DueCollections
{
    [Inject] private SalesFinanceService Finance { get; set; } = default!;
    [Inject] private BranchService Branches { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;
    [Inject] private IDialogService Dialogs { get; set; } = default!;

    private IReadOnlyList<DueCollectionRow> _items = Array.Empty<DueCollectionRow>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private Guid? _branchId;
    private DateTime? _from;
    private DateTime? _to;
    private Partner? _customer;
    private DueCollectionViewMode _viewMode = DueCollectionViewMode.PerSession;
    private DueCollectionCriterion _criterion = DueCollectionCriterion.ExecutedExceedsPaid;

    protected override string ScreenCode => ScreenCodes.SalesDueCollections;

    protected override async Task OnLoadAsync()
    {
        _branches = await Branches.OptionsAsync(Actor!);
        // الافتراضي فرع محدد (فرع المستخدم الحالي أو أول فرع مربوط) — لا فراغ،
        // و«كل الفروع» للسوبر أدمن فقط، كما في شاشة الحجوزات المنتهية.
        _branchId = Actor!.CurrentBranchId
                    ?? (Actor.AllowedBranchIds.Count > 0 ? Actor.AllowedBranchIds.First() : (Guid?)null)
                    ?? _branches.FirstOrDefault()?.Id;
        await ReloadAsync();
    }

    private async Task ReloadAsync() =>
        _items = await Finance.ListDueCollectionsAsync(Actor!, new DueCollectionsFilter
        {
            BranchId = _branchId,
            CustomerId = _customer?.Id,
            From = _from,
            To = _to,
            ViewMode = _viewMode,
            Criterion = _criterion
        });

    private Task OnBranchChanged(Guid? value)
    {
        _branchId = value;
        return RunAsync(ReloadAsync);
    }

    private Task OnFromChanged(DateTime? value)
    {
        _from = value;
        return RunAsync(ReloadAsync);
    }

    private Task OnToChanged(DateTime? value)
    {
        _to = value;
        return RunAsync(ReloadAsync);
    }

    private Task OnCustomerChanged(Partner? value)
    {
        _customer = value;
        return RunAsync(ReloadAsync);
    }

    private Task OnViewModeChanged(DueCollectionViewMode value)
    {
        _viewMode = value;
        return RunAsync(ReloadAsync);
    }

    private Task OnCriterionChanged(DueCollectionCriterion value)
    {
        _criterion = value;
        return RunAsync(ReloadAsync);
    }

    /// <summary>بحث العميل بنفس نمط خلية العميل في نقطة البيع (اسم/كود/تليفون).</summary>
    private async Task<IEnumerable<Partner>> SearchCustomers(string? search,
        CancellationToken ct) =>
        await Lookup.PartnersAsync(Actor!, PartnerKind.Customer, search, ct, _branchId);

    private static string CustomerLabel(Partner? customer)
    {
        if (customer is null) return "";
        var label = $"{customer.Code} — {customer.NameAr}";
        if (!string.IsNullOrWhiteSpace(customer.Phone)) label += $" — {customer.Phone}";
        return label;
    }

    /// <summary>فتح حوار التحميل بالنوع المختار مسبقًا؛ وبعد نجاحه تحديث القائمة.</summary>
    private async Task ChargeAsync(DueCollectionRow row, string kind)
    {
        var dialog = await Dialogs.ShowAsync<BookingChargeDialog>(
            T.T("booking_charge.title"),
            new DialogParameters
            {
                ["BranchId"] = row.BranchId,
                ["BookingId"] = row.BookingId,
                ["BookingLineId"] = row.BookingLineId,
                ["BookingNo"] = row.BookingNo,
                ["CustomerName"] = row.CustomerName,
                ["ItemName"] = row.ItemName,
                ["InitialKind"] = kind,
                ["CanChargeEmployee"] = Can(ActionCodes.ChargeToEmployee),
                ["CanChargeAccount"] = Can(ActionCodes.ChargeToAccount)
            },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if ((await dialog.Result) is { Canceled: false })
            await RunAsync(ReloadAsync);
    }

    private string BranchLabel(Guid? id) =>
        id is null
            ? T.T("accounting.all_branches")
            : _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    private string StatusText(DueCollectionRow row) =>
        row.PaidAmount <= 0
            ? T.T("treasury.unpaid")
            : row.PaidAmount < row.BookingTotal
                ? T.T("sales.partially_paid")
                : T.T("treasury.paid");

    private static Color StatusColor(DueCollectionRow row) =>
        row.PaidAmount <= 0
            ? Color.Error
            : row.PaidAmount < row.BookingTotal
                ? Color.Warning
                : Color.Success;
}
