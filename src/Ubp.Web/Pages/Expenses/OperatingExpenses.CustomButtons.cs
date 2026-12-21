using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Web.Services;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Expenses;

/// <summary>
/// أزرار مصروفات مخصصة من الإعدادات (0334): ضغط زر يفتح سطر تسجيل ظاهراً
/// في الشاشة بخلايا ذلك الزر فقط وزر «إضافة» بجانبه، بنفس منطق إضافة
/// متابعة العملاء، والحفظ ينشئ مستند مصروف تشغيلي عادي بحساب الزر.
/// </summary>
public partial class OperatingExpenses
{
    [Inject] private ExpenseButtonService ExpenseButtons { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;
    [Inject] private MasterDataService MasterData { get; set; } = default!;

    private IReadOnlyList<ExpenseButtonDefinition> _customButtons =
        Array.Empty<ExpenseButtonDefinition>();
    private ExpenseButtonDefinition? _activeButton;
    private string? _customError;

    // خلايا سطر التسجيل الحالي.
    private DateTime? _cbDate = DateTime.Today;
    private string? _cbDescription;
    private decimal? _cbAmount;
    private Guid? _cbTreasuryId;
    private bool _cbOnCredit;
    private Partner? _cbSupplier;
    private Employee? _cbEmployee;
    private ItemOption? _cbItem;
    private decimal? _cbQuantity = 1;
    private decimal? _cbUnitPrice;
    private Guid? _cbCostCenterId;
    private string? _cbNotes;
    private IReadOnlyList<TreasuryModel> _cbTreasuries = Array.Empty<TreasuryModel>();
    private IReadOnlyList<CostCenter> _cbCostCenters = Array.Empty<CostCenter>();
    private IReadOnlyList<Employee> _cbEmployees = Array.Empty<Employee>();

    private async Task LoadCustomButtonsAsync() =>
        _customButtons = await ExpenseButtons.ListActiveAsync(Actor!);

    /// <summary>ضغط زر مخصص: فتح سطر تسجيله بخلاياه وقيمه الافتراضية، أو تبديله.</summary>
    private async Task OpenCustomButtonAsync(ExpenseButtonDefinition button) =>
        await RunAsync(async () =>
        {
            if (_activeButton?.Id == button.Id)
            {
                _activeButton = null;
                return;
            }
            _activeButton = button;
            _customError = null;
            _cbDate = DateTime.Today;
            _cbDescription = button.DefaultDescription;
            _cbAmount = null;
            _cbOnCredit = button.DefaultOnCredit;
            _cbSupplier = button.DefaultSupplierId is { } supplierId
                ? await Lookup.PartnerAsync(Actor!, PartnerKind.Supplier, supplierId)
                : null;
            _cbEmployee = null;
            _cbItem = null;
            _cbQuantity = 1;
            _cbUnitPrice = null;
            _cbCostCenterId = null;
            _cbNotes = null;

            var branchId = _branchId ?? Actor!.CurrentBranchId;
            _cbTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
            _cbTreasuryId = button.DefaultTreasuryId is { } treasuryId
                            && _cbTreasuries.Any(t => t.Id == treasuryId)
                ? treasuryId
                : _cbTreasuries.FirstOrDefault()?.Id;
            _cbCostCenters = button.ShowCostCenter
                ? await Lookup.CostCentersAsync(Actor!, branchId)
                : Array.Empty<CostCenter>();
            _cbEmployees = button.ShowEmployee
                ? await MasterData.EmployeeBranchOptionsAsync(Actor!, branchId)
                : Array.Empty<Employee>();
        });

    private void CloseCustomButton()
    {
        _activeButton = null;
        _customError = null;
    }

    /// <summary>حفظ سطر التسجيل: مستند مصروف عادي بحساب الزر، والسطر يبقى لتسجيل آخر.</summary>
    private async Task AddCustomExpenseAsync()
    {
        if (_activeButton is not { } button || _busy) return;
        var branchId = _branchId ?? Actor!.CurrentBranchId;
        if (branchId is null) return;

        _busy = true;
        _customError = null;
        try
        {
            await ExpenseButtons.CreateExpenseAsync(Actor!, button.Id, new CustomExpenseInput
            {
                BranchId = branchId.Value,
                DocDate = _cbDate,
                Description = _cbDescription,
                Amount = _cbAmount,
                TreasuryId = _cbTreasuryId,
                OnCredit = _cbOnCredit,
                SupplierId = _cbSupplier?.Id,
                EmployeeId = _cbEmployee?.Id,
                ItemId = _cbItem?.Id,
                Quantity = _cbQuantity,
                UnitPrice = _cbUnitPrice,
                CostCenterId = _cbCostCenterId,
                Notes = _cbNotes
            });
            await LoadRowsAsync();
            // تتفرغ خلايا القيمة ويبقى السطر مفتوحاً لتسجيل آخر مثل المتابعة.
            _cbAmount = null;
            _cbUnitPrice = null;
            _cbItem = null;
            _cbNotes = null;
            if (string.IsNullOrWhiteSpace(button.DefaultDescription)) _cbDescription = null;
            ShowSuccess("expenses.saved");
        }
        catch (AppException ex)
        {
            // رسالة الخطأ في مكانها بجانب سطر التسجيل.
            _customError = ErrorText.Of(T, ex);
        }
        finally
        {
            _busy = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private Task<IEnumerable<Partner>> SearchCustomSuppliers(string? search,
        CancellationToken ct) =>
        SearchAsync(() => Lookup.PartnersAsync(Actor!, PartnerKind.Supplier, search, ct));

    private async Task<IEnumerable<ItemOption>> SearchCustomItems(string? search,
        CancellationToken ct)
    {
        var items = await Lookup.ItemsAsync(Actor!, search, 50, false,
            branchId: _branchId, ct: ct);
        // السطر المخزني يقبل صنفاً مخزنياً فقط كما في حوار المصروف.
        return items.Where(i => i.ItemType == "GOODS").ToList();
    }

    private Task<IEnumerable<Employee>> SearchCustomEmployees(string? search,
        CancellationToken ct) => Task.FromResult<IEnumerable<Employee>>(
        string.IsNullOrWhiteSpace(search)
            ? _cbEmployees.Take(50).ToList()
            : _cbEmployees.Where(e => e.NameAr.Contains(search.Trim(),
                    StringComparison.OrdinalIgnoreCase)
                || e.Code.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
                .Take(50).ToList());

    private async Task<IEnumerable<T>> SearchAsync<T>(
        Func<Task<IReadOnlyList<T>>> load) => await load();

    private static string CustomSupplierLabel(Partner? partner) =>
        partner is null ? string.Empty : $"{partner.Code} — {partner.NameAr}";

    private static string CustomItemLabel(ItemOption? item) =>
        item is null ? string.Empty : $"{item.Code} — {item.NameAr}";

    private static string CustomEmployeeLabel(Employee? employee) =>
        employee?.NameAr ?? string.Empty;
}
