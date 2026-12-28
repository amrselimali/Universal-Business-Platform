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
    private Guid? _cbBranchId;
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


    /// <summary>اسم عرض الخلية المخصص في سطر تسجيل الزر فقط (0336)، وفارغاً الاسم الأصلي.</summary>
    private string CellLabel(string? custom, string key) =>
        string.IsNullOrWhiteSpace(custom) ? T.T(key) : custom.Trim();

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
            CloseInline();
            _customError = null;
            // الفرع افتراضياً فرع الشاشة/الشفت الحالي، والتاريخ يوم التسجيل.
            _cbBranchId = _branchId ?? Actor!.CurrentBranchId
                          ?? _branches.FirstOrDefault()?.Id;
            _cbDate = DateTime.Today;
            _cbDescription = button.DefaultDescription;
            _cbAmount = button.DefaultAmount;
            _cbOnCredit = button.DefaultOnCredit;
            _cbSupplier = button.DefaultSupplierId is { } supplierId
                ? await Lookup.PartnerAsync(Actor!, PartnerKind.Supplier, supplierId)
                : null;
            _cbEmployee = null;
            _cbItem = button.DefaultItemId is { } itemId
                ? new ItemOption
                {
                    Id = itemId, Code = button.DefaultItemCode ?? "",
                    NameAr = button.DefaultItemName ?? "", ItemType = "GOODS"
                }
                : null;
            _cbQuantity = button.DefaultQuantity ?? 1;
            _cbUnitPrice = button.DefaultUnitPrice;
            _cbCostCenterId = button.DefaultCostCenterId;
            _cbNotes = button.DefaultNotes;
            _cbDate = DateTime.Today;

            var branchId = _cbBranchId;
            _cbTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
            _cbTreasuryId = button.DefaultTreasuryId is { } treasuryId
                            && _cbTreasuries.Any(t => t.Id == treasuryId)
                ? treasuryId
                : _cbTreasuries.FirstOrDefault()?.Id;
            _cbCostCenters = button.ShowCostCenter || button.CanShowDefaults
                ? await Lookup.CostCentersAsync(Actor!, branchId)
                : Array.Empty<CostCenter>();
            _cbEmployees = button.ShowEmployee || button.CanShowDefaults
                ? await MasterData.EmployeeBranchOptionsAsync(Actor!, branchId)
                : Array.Empty<Employee>();
            _cbEmployee = button.DefaultEmployeeId is { } employeeId
                ? _cbEmployees.FirstOrDefault(e => e.Id == employeeId)
                : null;
        });

    /// <summary>
    /// تغيير فرع سطر التسجيل (يظهر فقط لصاحب أكثر من فرع مصرّح به):
    /// خزائن الفرع وموظفوه ومراكز تكلفته تُعاد قراءتها لفرعه الجديد.
    /// </summary>
    private async Task OnCustomBranchChanged(Guid? branchId) =>
        await RunAsync(async () =>
        {
            _cbBranchId = branchId;
            if (_activeButton is not { } button) return;
            _cbTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
            _cbTreasuryId = button.DefaultTreasuryId is { } treasuryId
                            && _cbTreasuries.Any(t => t.Id == treasuryId)
                ? treasuryId
                : _cbTreasuries.FirstOrDefault()?.Id;
            _cbCostCenters = button.ShowCostCenter || button.CanShowDefaults
                ? await Lookup.CostCentersAsync(Actor!, branchId)
                : Array.Empty<CostCenter>();
            _cbEmployees = button.ShowEmployee || button.CanShowDefaults
                ? await MasterData.EmployeeBranchOptionsAsync(Actor!, branchId)
                : Array.Empty<Employee>();
            if (_cbEmployee is not null
                && _cbEmployees.All(e => e.Id != _cbEmployee.Id))
                _cbEmployee = null;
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
        var branchId = _cbBranchId ?? _branchId ?? Actor!.CurrentBranchId;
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
                // زر فيه كمية وسعر وحدة: القيمة معادلة كمية × سعر وحدة،
                // لا خلية إدخال، والخادم يعيد حسابها من سعر الوحدة.
                Amount = CbAmountIsFormula ? CbFormulaAmount : _cbAmount,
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
            // تعود خلايا القيمة لافتراضيات الزر ويبقى السطر لتسجيل آخر.
            _cbAmount = button.DefaultAmount;
            _cbUnitPrice = button.DefaultUnitPrice;
            _cbQuantity = button.DefaultQuantity ?? 1;
            _cbNotes = button.DefaultNotes;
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

    /// <summary>
    /// زر فيه كمية وسعر وحدة معلّمتان (كالاستلام): القيمة معادلة
    /// كمية × سعر وحدة للقراءة فقط تتحدث فوراً، لا خلية إدخال.
    /// بغيرهما تبقى القيمة إدخالاً مباشراً كما هي.
    /// </summary>
    private bool CbAmountIsFormula =>
        _activeButton is { ShowQuantity: true, ShowUnitPrice: true };

    private decimal CbFormulaAmount => Math.Round(
        (_cbQuantity ?? 0) * (_cbUnitPrice ?? 0), 2, MidpointRounding.AwayFromZero);

    // تعديل صاحب صلاحية الافتراضيات للمبلغ يلغي سعر الوحدة الافتراضي
    // والعكس، حتى تحكم القيمة التي غيّرها فعلاً.
    private void OnCustomAmountChanged(decimal? value)
    {
        if (CbAmountIsFormula) return;
        _cbAmount = value;
        if (_activeButton is { CanShowDefaults: true, ShowUnitPrice: false })
            _cbUnitPrice = null;
    }

    private void OnCustomUnitPriceChanged(decimal? value)
    {
        _cbUnitPrice = value;
        if (_activeButton is { CanShowDefaults: true, ShowAmount: false })
            _cbAmount = null;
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
