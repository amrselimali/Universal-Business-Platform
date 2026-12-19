using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// شاشة «تحصيلات مستحقة» — عرض للخدمات المنفذة ولم تُسدد كلياً أو جزئياً،
/// بفلاتر الفرع وتاريخ تنفيذ الجلسة والعميل، وبخياري العرض (لكل جلسة/مجمّع
/// لكل خدمة محجوزة) ومعيار الظهور (المنفذ أكبر من المدفوع/أي متبقي مستحق).
/// للقراءة فقط — زرارا التحميل على موظف/حساب في شاشة الخدمات المحجوزة وحدها.
/// </summary>
public partial class DueCollections
{
    [Inject] private SalesFinanceService Finance { get; set; } = default!;
    [Inject] private BranchService Branches { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;

    private IReadOnlyList<DueCollectionRow> _items = Array.Empty<DueCollectionRow>();
    private bool _truncated;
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

    private async Task ReloadAsync()
    {
        var result = await Finance.ListDueCollectionsAsync(Actor!, new DueCollectionsFilter
        {
            BranchId = _branchId,
            CustomerId = _customer?.Id,
            From = _from,
            To = _to,
            ViewMode = _viewMode,
            Criterion = _criterion
        });
        _items = result.Rows;
        _truncated = result.IsTruncated;
    }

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

    private string BranchLabel(Guid? id) =>
        id is null
            ? T.T("accounting.all_branches")
            : _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    // الحالة بالمتبقي الموحد لا بمقارنة المدفوع الصافي بإجمالي الحجز:
    // الأصلية بعد تحويل مدفوع والمستلمة المدفوعة بالتخصيص كلتاهما مسددة — 0315.
    private string StatusText(DueCollectionRow row) =>
        row.RemainingDue <= 0
            ? T.T("treasury.paid")
            : row.PaidAmount <= 0
                ? T.T("treasury.unpaid")
                : T.T("sales.partially_paid");

    private static Color StatusColor(DueCollectionRow row) =>
        row.RemainingDue <= 0
            ? Color.Success
            : row.PaidAmount <= 0
                ? Color.Error
                : Color.Warning;
}
