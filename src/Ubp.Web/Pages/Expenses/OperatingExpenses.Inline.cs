using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Expenses;

/// <summary>
/// أزرار شاشة مصروفات تشغيلية الحالية (0338): كل زر يعرض سطر تسجيل ظاهراً
/// في الشاشة نفسها بخلايا نوعه وزر «إضافة» بجانبه، بنفس طريقة أزرار
/// المصروفات المخصصة ودون فتح حوار جديد. حقول كل نوع وإلزامها وحساباتها
/// وترحيلها وصلاحياتها كما كانت في حواراتها. إظهار كل زر من إعدادات
/// الشركة، والافتراضي ظاهر.
/// </summary>
public partial class OperatingExpenses
{
    [Inject] private ISettingsService AppSettings { get; set; } = default!;
    [Inject] private TreasuryService TreasuryApi { get; set; } = default!;
    [Inject] private EmployeeAdvanceService AdvancesApi { get; set; } = default!;
    [Inject] private StockDocumentService StockDocuments { get; set; } = default!;
    [Inject] private PermissionService PermissionsApi { get; set; } = default!;
    [Inject] private BuiltinExpenseButtonService BuiltinButtons { get; set; } = default!;

    private enum InlineKind { None, Expense, Handover, Advance, Transfer, Return, Deferred, TreasuryTransfer, EmployeeDeduction }

    private InlineKind _inlineKind = InlineKind.None;
    private AppSettings _screenSettings = new();
    private IReadOnlyList<BuiltinButtonDefinition> _builtinDefs =
        Array.Empty<BuiltinButtonDefinition>();
    private IReadOnlyList<Partner> _inSuppliers = Array.Empty<Partner>();

    private BuiltinButtonDefinition Def(string key) =>
        _builtinDefs.FirstOrDefault(d => d.ButtonKey == key)
        ?? new BuiltinButtonDefinition { ButtonKey = key };
    private bool CellVisible(string button, string cell) => Def(button).Cell(cell).Visible;
    private string CellTitle(string button, string cell)
    {
        var catalog = BuiltinExpenseButtons.Cells(button).First(c => c.Key == cell);
        var label = Def(button).Cell(cell).Label;
        return string.IsNullOrWhiteSpace(label) ? T.T(catalog.LabelKey) : label;
    }
    private sealed record OrderedButton(string? Key,
        ExpenseButtonDefinition? Custom, int SortOrder, int Sequence);

    /// <summary>كل أزرار الشاشة حالية ومخصصة بترتيب أرقام تعريفاتها (0341)،
    /// وعند التساوي الترتيب الحالي.</summary>
    private IReadOnlyList<OrderedButton> OrderedButtons()
    {
        var entries = BuiltinExpenseButtons.Keys
            .Select((key, i) => new OrderedButton(key, null, Def(key).SortOrder, i))
            .Concat(_customButtons.Select((custom, i) => new OrderedButton(
                null, custom, custom.SortOrder, 100 + i)));
        return entries.OrderBy(e => e.SortOrder).ThenBy(e => e.Sequence).ToList();
    }

    private string ButtonTitle(string button)
    {
        var name = Def(button).CustomName;
        return string.IsNullOrWhiteSpace(name)
            ? T.T(BuiltinExpenseButtons.NameKey(button)) : name;
    }
    private string? CellDefault(string button, string cell) =>
        Def(button).Cell(cell).DefaultValue;
    private Guid? CellDefaultGuid(string button, string cell) =>
        Guid.TryParse(CellDefault(button, cell), out var value) ? value : null;
    private decimal? CellDefaultDecimal(string button, string cell) =>
        decimal.TryParse(CellDefault(button, cell),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value : null;
    private string? _inlineError;
    private bool _inCanPost;
    private bool _inCanControl;

    private IReadOnlyList<TreasuryModel> _inTreasuries = Array.Empty<TreasuryModel>();
    private IReadOnlyList<CostCenter> _inCostCenters = Array.Empty<CostCenter>();
    private IReadOnlyList<Warehouse> _inWarehouses = Array.Empty<Warehouse>();
    private IReadOnlyList<Employee> _inEmployees = Array.Empty<Employee>();
    private IReadOnlyList<Account> _inAccounts = Array.Empty<Account>();
    private IReadOnlyList<Branch> _inCompanyBranches = Array.Empty<Branch>();

    private Guid? ScreenBranchId => _branchId ?? _branches.FirstOrDefault()?.Id;

    private async Task LoadScreenSettingsAsync()
    {
        _screenSettings = await AppSettings.GetAsync();
        _builtinDefs = await BuiltinButtons.ListAsync(Actor!);
    }

    /// <summary>ضغط زر حالي: فتح سطر تسجيله أو إغلاقه، وضغط آخر يبدّله.</summary>
    private async Task ToggleInlineAsync(InlineKind kind) => await RunAsync(async () =>
    {
        if (_inlineKind == kind)
        {
            _inlineKind = InlineKind.None;
            return;
        }
        CloseCustomButton();
        _inlineKind = kind;
        _inlineError = null;
        var branchId = ScreenBranchId;
        _inTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
        _inCostCenters = await Lookup.CostCentersAsync(Actor!, branchId);
        _inWarehouses = await Lookup.WarehousesAsync(Actor!);
        _inEmployees = await MasterData.EmployeeBranchOptionsAsync(Actor!, branchId);
        _inAccounts = await Lookup.PostableAccountsAsync(Actor!);
        _inSuppliers = await Lookup.PartnersAsync(Actor!, PartnerKind.Supplier, null);
        _inCompanyBranches = await BranchApi.CompanyOptionsAsync(Actor!);
        _inCanPost = await PermissionsApi.HasAsync(Actor!,
            ScreenCodes.OperatingExpenses, ActionCodes.Post);
        _inCanControl = await PermissionsApi.HasAsync(Actor!,
            ScreenCodes.OperatingExpenses, ActionCodes.AdvanceSourceControl);
        ResetInline(kind);
        if (kind == InlineKind.TreasuryTransfer)
            await LoadTtTreasuriesAsync(_ttBranchId);
        if (kind == InlineKind.Deferred) await LoadDeferredOptionsAsync();
        if (kind == InlineKind.EmployeeDeduction)
        {
            await LoadEdTreasuriesAsync(_edBranchId);
            _edEmployees = await MasterData.EmployeeBranchOptionsAsync(Actor!,
                _edBranchId, timeManagedOnly: true);
            _edEmployee ??= _edEmployees.FirstOrDefault(x =>
                x.Id == CellDefaultGuid(BuiltinExpenseButtons.EmployeeDeduction, "employee"));
        }
    });

    private void CloseInline()
    {
        _inlineKind = InlineKind.None;
        _inlineError = null;
    }

    private void ResetInline(InlineKind kind)
    {
        var branchId = ScreenBranchId;
        _exBranchId = CellDefaultGuid(BuiltinExpenseButtons.Expense, "branch") ?? branchId;
        _exDate = DateTime.TryParse(CellDefault(BuiltinExpenseButtons.Expense, "date"),
            out var exDate) ? exDate : DateTime.Today;
        _exSupplier = _inSuppliers.FirstOrDefault(x =>
            x.Id == CellDefaultGuid(BuiltinExpenseButtons.Expense, "supplier"));
        _exOnCredit = bool.TryParse(CellDefault(BuiltinExpenseButtons.Expense, "on_credit"),
            out var onCredit) && onCredit;
        _exTreasuryId = CellDefaultGuid(BuiltinExpenseButtons.Expense, "treasury")
                        ?? _inTreasuries.FirstOrDefault()?.Id;
        _exLines = new() { NewExpenseLine() };
        _hoTreasuryId = CellDefaultGuid(BuiltinExpenseButtons.CashHandover, "treasury")
                        ?? _inTreasuries.FirstOrDefault()?.Id ?? Guid.Empty;
        _hoAmount = CellDefaultDecimal(BuiltinExpenseButtons.CashHandover, "amount") ?? 0;
        _hoCommission = CellDefaultDecimal(BuiltinExpenseButtons.CashHandover, "commission") ?? 0;
        _hoNotes = CellDefault(BuiltinExpenseButtons.CashHandover, "notes");
        _adBranchId = CellDefaultGuid(BuiltinExpenseButtons.EmployeeAdvance, "branch") ?? branchId;
        _adEmployee = _inEmployees.FirstOrDefault(x =>
            x.Id == CellDefaultGuid(BuiltinExpenseButtons.EmployeeAdvance, "employee"));
        _adTreasury = _inTreasuries.FirstOrDefault(x =>
            x.Id == CellDefaultGuid(BuiltinExpenseButtons.EmployeeAdvance, "treasury"));
        _adAccountId = CellDefaultGuid(BuiltinExpenseButtons.EmployeeAdvance, "account");
        _adSource = CellDefault(BuiltinExpenseButtons.EmployeeAdvance, "source") ?? "treasury";
        _adAmount = CellDefaultDecimal(BuiltinExpenseButtons.EmployeeAdvance, "amount") ?? 0;
        _adDate = DateTime.TryParse(CellDefault(BuiltinExpenseButtons.EmployeeAdvance, "date"),
            out var adDate) ? adDate : DateTime.Today;
        _adInstallments = int.TryParse(
            CellDefault(BuiltinExpenseButtons.EmployeeAdvance, "installments"),
            out var installments) ? installments : 1;
        _adNotes = CellDefault(BuiltinExpenseButtons.EmployeeAdvance, "notes");
        _trItem = null;
        _trQuantity = CellDefaultDecimal(BuiltinExpenseButtons.ItemTransfer, "quantity") ?? 0;
        _trToBranchId = CellDefaultGuid(BuiltinExpenseButtons.ItemTransfer, "to_branch")
                        ?? _inCompanyBranches.FirstOrDefault(b => b.Id != branchId)?.Id
                        ?? Guid.Empty;
        _rtSourceType = CellDefault(BuiltinExpenseButtons.PurchaseReturn, "source_type")
                        ?? PurchaseReturnSourceTypes.OperatingExpense;
        _rtSupplier = _inSuppliers.FirstOrDefault(x =>
            x.Id == CellDefaultGuid(BuiltinExpenseButtons.PurchaseReturn, "supplier"));
        _rtInvoice = null;
        _rtExpense = null;
        _rtExpenseDocs = new();
        _rtLines = new();
        _rtDate = DateTime.TryParse(CellDefault(BuiltinExpenseButtons.PurchaseReturn, "date"),
            out var rtDate) ? rtDate : DateTime.Today;
        _rtMethod = CellDefault(BuiltinExpenseButtons.PurchaseReturn, "method")
                    ?? PurchaseReturnMethods.Supplier;
        _rtTreasuryId = CellDefaultGuid(BuiltinExpenseButtons.PurchaseReturn, "treasury")
                        ?? _inTreasuries.FirstOrDefault()?.Id;
        _rtNotes = CellDefault(BuiltinExpenseButtons.PurchaseReturn, "notes");
        _dpExpense = null;
        _dpAmount = CellDefaultDecimal(BuiltinExpenseButtons.DeferredPayment,
            "amount") ?? 0;
        _dpTreasuryId = CellDefaultGuid(BuiltinExpenseButtons.DeferredPayment,
                            "treasury")
                        ?? _inTreasuries.FirstOrDefault()?.Id;
        _dpNotes = CellDefault(BuiltinExpenseButtons.DeferredPayment, "notes");
        var ttDefaultBranch = CellDefaultGuid(
            BuiltinExpenseButtons.TreasuryTransfer, "branch");
        _ttBranchId = ttDefaultBranch is { } ttBranch
                      && _branches.Any(b => b.Id == ttBranch)
            ? ttBranch : branchId;
        _ttFromId = CellDefaultGuid(BuiltinExpenseButtons.TreasuryTransfer, "from_treasury")
                    ?? _inTreasuries.FirstOrDefault()?.Id ?? Guid.Empty;
        _ttToId = CellDefaultGuid(BuiltinExpenseButtons.TreasuryTransfer, "to_treasury")
                  ?? _inTreasuries.FirstOrDefault(t => t.Id != _ttFromId)?.Id
                  ?? Guid.Empty;
        _ttAmount = CellDefaultDecimal(BuiltinExpenseButtons.TreasuryTransfer, "amount") ?? 0;
        _ttNotes = CellDefault(BuiltinExpenseButtons.TreasuryTransfer, "notes");
        _edBranchId = CellDefaultGuid(BuiltinExpenseButtons.EmployeeDeduction, "branch") ?? branchId;
        _edSupplier = _inSuppliers.FirstOrDefault(x =>
            x.Id == CellDefaultGuid(BuiltinExpenseButtons.EmployeeDeduction, "supplier"));
        _edEmployee = _edEmployees.FirstOrDefault(x =>
            x.Id == CellDefaultGuid(BuiltinExpenseButtons.EmployeeDeduction, "employee"));
        _edTreasuryId = CellDefaultGuid(BuiltinExpenseButtons.EmployeeDeduction, "treasury");
        _edAmount = CellDefaultDecimal(BuiltinExpenseButtons.EmployeeDeduction, "amount") ?? 0;
        _edNotes = null;
        _ = kind;
    }

    private async Task SaveInlineAsync(Func<Task> save)
    {
        if (_busy) return;
        _busy = true;
        _inlineError = null;
        try
        {
            await save();
            await LoadRowsAsync();
            ResetInline(_inlineKind);
            if (_inlineKind == InlineKind.TreasuryTransfer)
                await LoadTtTreasuriesAsync(_ttBranchId);
            if (_inlineKind == InlineKind.EmployeeDeduction)
                await LoadEdTreasuriesAsync(_edBranchId);
            ShowSuccess("expenses.saved");
        }
        catch (AppException ex)
        {
            _inlineError = ErrorText.Of(T, ex);
        }
        finally
        {
            _busy = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private void InlineError(string key) => _inlineError = T.T(key);

    // ---------- مصروف ----------
    private sealed class InlineExpenseLine
    {
        public string? Description { get; set; }
        public ItemOption? Item { get; set; }
        public Guid? WarehouseId { get; set; }
        public Guid? CostCenterId { get; set; }
        public decimal Quantity { get; set; } = 1;
        public decimal UnitPrice { get; set; }
        public decimal Amount => Math.Round(Quantity * UnitPrice, 2,
            MidpointRounding.AwayFromZero);
    }

    private InlineExpenseLine NewExpenseLine() => new()
    {
        Description = CellDefault(BuiltinExpenseButtons.Expense, "description"),
        WarehouseId = CellDefaultGuid(BuiltinExpenseButtons.Expense, "warehouse"),
        CostCenterId = CellDefaultGuid(BuiltinExpenseButtons.Expense, "cost_center"),
        Quantity = CellDefaultDecimal(BuiltinExpenseButtons.Expense, "quantity") ?? 1,
        UnitPrice = CellDefaultDecimal(BuiltinExpenseButtons.Expense, "unit_price") ?? 0
    };

    private Guid? _exBranchId;
    private DateTime? _exDate = DateTime.Today;
    private Partner? _exSupplier;
    private bool _exOnCredit;
    private Guid? _exTreasuryId;
    private List<InlineExpenseLine> _exLines = new() { new InlineExpenseLine() };
    private decimal ExTotal => Math.Round(_exLines.Sum(l => l.Amount), 2,
        MidpointRounding.AwayFromZero);
    private IReadOnlyList<Warehouse> ExWarehouses => _exBranchId is null
        ? _inWarehouses
        : _inWarehouses.Where(w => w.BranchIds.Count == 0
                                   || w.BranchIds.Contains(_exBranchId.Value)).ToList();

    private async Task OnExBranchChanged(Guid? branchId)
    {
        _exBranchId = branchId;
        foreach (var line in _exLines) line.WarehouseId = null;
        _inTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
        _inCostCenters = await Lookup.CostCentersAsync(Actor!, branchId);
        _exTreasuryId = _inTreasuries.FirstOrDefault()?.Id;
    }

    private void OnExItemChanged(InlineExpenseLine line, ItemOption? item)
    {
        line.Item = item;
        line.WarehouseId = item is null ? null
            : line.WarehouseId ?? ExWarehouses.FirstOrDefault()?.Id;
    }

    private Task AddExpenseInlineAsync(bool post) => SaveInlineAsync(async () =>
    {
        var lines = _exLines.Where(l => l.Quantity > 0 && l.UnitPrice > 0).ToList();
        if (_exDate is null || _exBranchId is null || _exSupplier is null
            || (!_exOnCredit && _exTreasuryId is null) || lines.Count == 0)
        {
            throw new ValidationAppException("validation.required_fields");
        }
        var saved = await Expenses.CreateAsync(Actor!, new OperatingExpenseInput
        {
            BranchId = _exBranchId.Value,
            DocDate = _exDate.Value,
            SupplierId = _exSupplier.Id,
            TreasuryId = _exOnCredit ? null : _exTreasuryId,
            Lines = lines.Select(l => new OperatingExpenseLineInput
            {
                ItemId = l.Item?.Id,
                UnitId = l.Item?.BaseUnitId,
                WarehouseId = l.Item is null ? null : l.WarehouseId,
                CostCenterId = l.CostCenterId,
                Description = l.Description,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice
            }).ToList()
        });
        if (post)
        {
            try { await Expenses.PostAsync(Actor!, saved.Id); }
            catch (AppException ex) { _inlineError = ErrorText.Of(T, ex); }
        }
    });

    // ---------- تسليم نقدية ----------
    private Guid _hoTreasuryId;
    private decimal _hoAmount;
    private decimal _hoCommission;
    private string? _hoNotes;
    private TreasuryModel? HoSelected =>
        _inTreasuries.FirstOrDefault(t => t.Id == _hoTreasuryId);
    private bool HoFollowInShift => HoSelected?.FollowInShift == true;

    private void OnHoTreasuryChanged(Guid value)
    {
        _hoTreasuryId = value;
        _hoCommission = 0;
    }

    private Task AddHandoverInlineAsync() => SaveInlineAsync(async () =>
    {
        if (ScreenBranchId is not { } branchId || _hoTreasuryId == Guid.Empty
            || _hoAmount <= 0)
        {
            throw new ValidationAppException("validation.required_fields");
        }
        await TreasuryApi.CreateCashHandoverAsync(Actor!, new CashHandoverInput
        {
            BranchId = branchId, TreasuryId = _hoTreasuryId,
            ClearingAccountId = Guid.Empty, Amount = _hoAmount,
            CommissionAmount = HoFollowInShift ? _hoCommission : 0,
            DocDate = DateTime.Today, Notes = _hoNotes
        });
    });

    // ---------- تحويل بين الخزائن ----------
    private Guid? _ttBranchId;
    private Guid _ttFromId;
    private Guid _ttToId;
    private decimal _ttAmount;
    private string? _ttNotes;

    /// <summary>خزائن فرع خلية التحويل: تغيير الفرع يعيد تحميل قائمتي
    /// المصدر والمستلمة من فرعه، ويبقي الاختيار إن ظل ضمنها.</summary>
    private async Task LoadTtTreasuriesAsync(Guid? branchId)
    {
        _inTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
        if (_inTreasuries.All(t => t.Id != _ttFromId))
            _ttFromId = _inTreasuries.FirstOrDefault(t => t.Id ==
                            CellDefaultGuid(BuiltinExpenseButtons.TreasuryTransfer,
                                "from_treasury"))?.Id
                        ?? _inTreasuries.FirstOrDefault()?.Id ?? Guid.Empty;
        if (_inTreasuries.All(t => t.Id != _ttToId) || _ttToId == _ttFromId)
            _ttToId = _inTreasuries.FirstOrDefault(t => t.Id != _ttFromId && t.Id ==
                            CellDefaultGuid(BuiltinExpenseButtons.TreasuryTransfer,
                                "to_treasury"))?.Id
                      ?? _inTreasuries.FirstOrDefault(t => t.Id != _ttFromId)?.Id
                      ?? Guid.Empty;
    }

    private async Task OnTtBranchChanged(Guid? branchId)
    {
        _ttBranchId = branchId;
        await LoadTtTreasuriesAsync(branchId);
    }

    private Task AddTreasuryTransferInlineAsync() => SaveInlineAsync(async () =>
    {
        if ((_ttBranchId ?? ScreenBranchId) is not { } branchId
            || _branches.All(b => b.Id != branchId)
            || _ttFromId == Guid.Empty
            || _ttToId == Guid.Empty || _ttFromId == _ttToId || _ttAmount <= 0)
        {
            throw new ValidationAppException("validation.required_fields");
        }
        await TreasuryApi.CreateTreasuryTransferAsync(Actor!, new TreasuryTransferInput
        {
            BranchId = branchId, FromTreasuryId = _ttFromId,
            ToTreasuryId = _ttToId, Amount = _ttAmount, Notes = _ttNotes
        });
    });

    // ---------- صرف سلفة ----------
    private Guid? _adBranchId;
    private Employee? _adEmployee;
    private TreasuryModel? _adTreasury;
    private Guid? _adAccountId;
    private string _adSource = "treasury";
    private decimal _adAmount;
    private DateTime? _adDate = DateTime.Today;
    private int? _adInstallments = 1;
    private string? _adNotes;

    private async Task OnAdBranchChanged(Guid? branchId)
    {
        _adBranchId = branchId;
        _inEmployees = await MasterData.EmployeeBranchOptionsAsync(Actor!, branchId);
        _inTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
        _adEmployee = null;
        _adTreasury = null;
    }

    private Task<IEnumerable<Employee>> SearchAdEmployees(string? search,
        CancellationToken ct)
    {
        var text = search?.Trim() ?? "";
        var items = string.IsNullOrEmpty(text)
            ? _inEmployees
            : _inEmployees.Where(e =>
                    e.NameAr.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || (e.NameEn?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                    || e.Code.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return Task.FromResult<IEnumerable<Employee>>(items.Take(50).ToList());
    }

    private Task<IEnumerable<TreasuryModel>> SearchAdTreasuries(string? search,
        CancellationToken ct)
    {
        var text = search?.Trim() ?? "";
        var items = string.IsNullOrEmpty(text)
            ? _inTreasuries
            : _inTreasuries.Where(t =>
                    t.NameAr.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || t.Code.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return Task.FromResult<IEnumerable<TreasuryModel>>(items.Take(50).ToList());
    }

    private Task AddAdvanceInlineAsync() => SaveInlineAsync(async () =>
    {
        var sourceReady = _adSource == "treasury"
            ? _adTreasury is not null
            : _adAccountId is not null;
        if (_adBranchId is null || _adEmployee is null || _adAmount <= 0 || !sourceReady)
        {
            throw new ValidationAppException("validation.required_fields");
        }
        await AdvancesApi.CreateAsync(Actor!, new EmployeeAdvanceInput
        {
            BranchId = _adBranchId.Value, EmployeeId = _adEmployee.Id,
            TreasuryId = _adSource == "treasury" ? _adTreasury!.Id : Guid.Empty,
            CreditAccountId = _adSource == "account" ? _adAccountId : null,
            ChargeAccountId = null, Amount = _adAmount,
            DocDate = _inCanControl ? _adDate ?? DateTime.Today : DateTime.Today,
            Notes = _adNotes,
            RequestedInstallments = _inCanControl ? _adInstallments : 1,
            PostImmediately = false
        });
    });

    // ---------- يخصم من موظف ----------
    private Guid? _edBranchId;
    private Partner? _edSupplier;
    private Employee? _edEmployee;
    private Guid? _edTreasuryId;
    private decimal _edAmount;
    private string? _edNotes;
    private IReadOnlyList<Employee> _edEmployees = Array.Empty<Employee>();
    private IReadOnlyList<TreasuryModel> _edTreasuries = Array.Empty<TreasuryModel>();

    /// <summary>خزائن فرع سطر «يخصم من موظف» (الفرع/العامة المرتبطة به):
    /// الاختيار يبقى إن ظل ضمنها، وإلا افتراضي الإعدادات إن كان ضمنها،
    /// وإلا فارغاً فيبقى المصروف آجلاً على المورد.</summary>
    private async Task LoadEdTreasuriesAsync(Guid? branchId)
    {
        _edTreasuries = await Lookup.TreasuriesAsync(Actor!, branchId);
        if (_edTreasuryId is { } selected
            && _edTreasuries.All(t => t.Id != selected))
            _edTreasuryId = _edTreasuries.FirstOrDefault(t => t.Id ==
                                CellDefaultGuid(BuiltinExpenseButtons.EmployeeDeduction,
                                    "treasury"))?.Id;
    }

    private async Task OnEdBranchChanged(Guid? branchId)
    {
        _edBranchId = branchId;
        await LoadEdTreasuriesAsync(branchId);
        _edEmployees = await MasterData.EmployeeBranchOptionsAsync(Actor!,
            branchId, timeManagedOnly: true);
        _edEmployee = null;
    }

    private Task<IEnumerable<Employee>> SearchEdEmployees(string? search,
        CancellationToken ct)
    {
        var text = search?.Trim() ?? "";
        var items = string.IsNullOrEmpty(text)
            ? _edEmployees
            : _edEmployees.Where(e =>
                    e.NameAr.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || (e.NameEn?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                    || e.Code.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return Task.FromResult<IEnumerable<Employee>>(items.Take(50).ToList());
    }

    private Task AddEmployeeDeductionInlineAsync() => SaveInlineAsync(async () =>
    {
        // الخلية المخفية من الإعدادات تعمل بقيمتها الافتراضية خادميًا،
        // وشرح المصروف في الملاحظات إجباري دائمًا. فشل التحقق يُرمى
        // استثناءً يسمي الحقل الناقص باسمه الظاهر في السطر، لا رسالة
        // عامة وعودة، وإلا صفّر SaveInlineAsync النموذج (فتمسح
        // الملاحظات المدخلة) وأظهر نجاحاً مع الخطأ رغم عدم الحفظ.
        var key = BuiltinExpenseButtons.EmployeeDeduction;
        string? missing =
            _edBranchId is null ? CellTitle(key, "branch")
            : _edSupplier is null && CellVisible(key, "supplier")
                ? CellTitle(key, "supplier")
            : _edEmployee is null && CellVisible(key, "employee")
                ? CellTitle(key, "employee")
            : _edAmount <= 0 && CellVisible(key, "amount")
                ? CellTitle(key, "amount")
            : string.IsNullOrWhiteSpace(_edNotes)
                ? T.T("expenses.employee_deduction_notes")
            : null;
        if (missing is not null)
            throw new ValidationAppException("validation.field_required_named",
                new Dictionary<string, string> { ["field"] = missing });
        await Expenses.CreateEmployeeDeductionAsync(Actor!,
            new EmployeeDeductionExpenseInput
            {
                BranchId = _edBranchId.Value, SupplierId = _edSupplier?.Id ?? Guid.Empty,
                EmployeeId = _edEmployee?.Id ?? Guid.Empty, TreasuryId = _edTreasuryId,
                AccountId = Guid.Empty, Amount = _edAmount, Notes = _edNotes
            });
    });

    // ---------- تحويل صنف إلى فرع آخر ----------
    private ItemOption? _trItem;
    private decimal _trQuantity;
    private Guid _trToBranchId;
    private IReadOnlyList<Branch> TrToBranches =>
        _inCompanyBranches.Where(b => b.Id != ScreenBranchId).ToList();
    private string TrSourceName =>
        _branches.FirstOrDefault(b => b.Id == ScreenBranchId)?.NameAr ?? "—";
    private string TrToName =>
        _inCompanyBranches.FirstOrDefault(b => b.Id == _trToBranchId)?.NameAr ?? "—";

    private Task AddTransferInlineAsync() => SaveInlineAsync(async () =>
    {
        if (ScreenBranchId is not { } branchId || _trItem is null || _trQuantity <= 0
            || _trToBranchId == Guid.Empty)
        {
            throw new ValidationAppException("validation.required_fields");
        }
        await StockDocuments.CreateBranchTransferDraftAsync(Actor!,
            new StockDocumentInput
            {
                DocType = StockDocumentTypes.Transfer, DocDate = DateTime.Today,
                BranchId = branchId, ToBranchId = _trToBranchId,
                Notes = $"{T.T("expenses.item_transfer")} — {TrToName}",
                Lines =
                {
                    new StockDocumentLineInput
                    {
                        ItemId = _trItem.Id, UnitId = _trItem.BaseUnitId,
                        Quantity = _trQuantity
                    }
                }
            });
    });

    // ---------- مرتجعات مشتريات ----------
    private sealed class InlineReturnLine
    {
        public Guid OriginalLineId { get; set; }
        public Guid? OperatingExpenseLineId { get; set; }
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public Guid WarehouseId { get; set; }
        public string? ItemCode { get; set; }
        public string? ItemName { get; set; }
        public decimal OriginalQty { get; set; }
        public decimal ReturnedQty { get; set; }
        public decimal ReturnableQty { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Amount => Math.Round(Quantity * UnitPrice, 2,
            MidpointRounding.AwayFromZero);
    }

    private sealed class InlineExpenseDoc
    {
        public Guid ExpenseId { get; set; }
        public string? DocNo { get; set; }
        public DateTime DocDate { get; set; }
        public decimal Total { get; set; }
        public List<InlineReturnLine> Lines { get; set; } = new();
    }

    private string _rtSourceType = PurchaseReturnSourceTypes.OperatingExpense;
    private Partner? _rtSupplier;
    private PurchaseReturnInvoiceOption? _rtInvoice;
    private InlineExpenseDoc? _rtExpense;
    private List<InlineExpenseDoc> _rtExpenseDocs = new();
    private List<InlineReturnLine> _rtLines = new();
    private DateTime? _rtDate = DateTime.Today;
    private string _rtMethod = PurchaseReturnMethods.Supplier;
    private Guid? _rtTreasuryId;
    private string? _rtNotes;
    private bool RtIsExpenseSource =>
        _rtSourceType == PurchaseReturnSourceTypes.OperatingExpense;
    private bool RtHasSource => RtIsExpenseSource
        ? _rtExpense is not null : _rtInvoice is not null;
    private decimal RtTotal => Math.Round(_rtLines.Sum(l => l.Amount), 2,
        MidpointRounding.AwayFromZero);

    private async Task OnRtSourceTypeChanged(string sourceType)
    {
        _rtSourceType = sourceType;
        _rtInvoice = null;
        _rtExpense = null;
        _rtExpenseDocs = new();
        _rtLines = new();
        if (RtIsExpenseSource && _rtSupplier is not null) await LoadRtExpenseDocsAsync();
    }

    private async Task OnRtSupplierChanged(Partner? supplier)
    {
        _rtSupplier = supplier;
        _rtInvoice = null;
        _rtExpense = null;
        _rtExpenseDocs = new();
        _rtLines = new();
        if (RtIsExpenseSource && _rtSupplier is not null) await LoadRtExpenseDocsAsync();
    }

    private async Task LoadRtExpenseDocsAsync()
    {
        if (_rtSupplier is null || ScreenBranchId is not { } branchId)
        {
            _rtExpenseDocs = new();
            return;
        }
        var rawLines = await PurchaseReturns.ListOperatingExpenseStockLinesAsync(
            Actor!, branchId, null, CancellationToken.None);
        _rtExpenseDocs = rawLines
            .Where(x => x.SupplierId == _rtSupplier.Id && x.ReturnableQty > 0)
            .GroupBy(x => new { x.ExpenseId, x.ExpenseDocNo, x.ExpenseDocDate })
            .Select(g => new InlineExpenseDoc
            {
                ExpenseId = g.Key.ExpenseId,
                DocNo = g.Key.ExpenseDocNo,
                DocDate = g.Key.ExpenseDocDate,
                Total = Math.Round(g.Sum(x => x.ReturnableQty * x.UnitPrice), 2,
                    MidpointRounding.AwayFromZero),
                Lines = g.Select(x => new InlineReturnLine
                {
                    OperatingExpenseLineId = x.Id, ItemId = x.ItemId,
                    UnitId = x.UnitId, WarehouseId = x.WarehouseId,
                    ItemCode = x.ItemCode, ItemName = x.ItemName,
                    OriginalQty = x.OriginalQty, ReturnedQty = x.ReturnedQty,
                    ReturnableQty = x.ReturnableQty, UnitPrice = x.UnitPrice
                }).ToList()
            })
            .OrderByDescending(x => x.DocDate)
            .ToList();
    }

    private Task<IEnumerable<PurchaseReturnInvoiceOption>> SearchRtInvoices(
        string? search, CancellationToken ct) =>
        _rtSupplier is null || ScreenBranchId is not { } branchId
            ? Task.FromResult<IEnumerable<PurchaseReturnInvoiceOption>>(
                Array.Empty<PurchaseReturnInvoiceOption>())
            : SearchAsync(() => PurchaseReturns.ListInvoicesAsync(
                Actor!, branchId, _rtSupplier.Id, search, ct));

    private void OnRtInvoiceChanged(PurchaseReturnInvoiceOption? invoice)
    {
        _rtInvoice = invoice;
        _rtLines = invoice?.Lines.Select(line => new InlineReturnLine
        {
            OriginalLineId = line.OriginalLineId, ItemId = line.ItemId,
            UnitId = line.UnitId, WarehouseId = line.WarehouseId,
            ItemCode = line.ItemCode, ItemName = line.ItemName,
            OriginalQty = line.Quantity, ReturnedQty = line.ReturnedQty,
            ReturnableQty = line.ReturnableQty, UnitPrice = line.UnitPrice,
            Quantity = CellDefaultDecimal(BuiltinExpenseButtons.PurchaseReturn,
                "return_quantity") ?? 0
        }).ToList() ?? new();
    }

    private void OnRtExpenseChanged(InlineExpenseDoc? doc)
    {
        _rtExpense = doc;
        _rtLines = doc?.Lines.Select(line => new InlineReturnLine
        {
            OperatingExpenseLineId = line.OperatingExpenseLineId,
            ItemId = line.ItemId, UnitId = line.UnitId,
            WarehouseId = line.WarehouseId, ItemCode = line.ItemCode,
            ItemName = line.ItemName, OriginalQty = line.OriginalQty,
            ReturnedQty = line.ReturnedQty, ReturnableQty = line.ReturnableQty,
            UnitPrice = line.UnitPrice
        }).ToList() ?? new();
    }

    private static string RtInvoiceLabel(PurchaseReturnInvoiceOption? invoice) =>
        invoice is null ? ""
        : $"{invoice.DocNo} — {invoice.DocDate:yyyy-MM-dd} — {invoice.Total:N2}"
          + (invoice.Status == "draft" ? " (مسودة)" : "");

    private static string RtExpenseLabel(InlineExpenseDoc? doc) =>
        doc is null ? "" : $"{doc.DocNo} — {doc.DocDate:yyyy-MM-dd} — متاح: {doc.Total:N2}";

    private Task AddReturnInlineAsync() => SaveInlineAsync(async () =>
    {
        var lines = _rtLines.Where(l => l.Quantity > 0).ToList();
        if (ScreenBranchId is not { } branchId || _rtSupplier is null || !RtHasSource
            || _rtDate is null || lines.Count == 0
            || (_rtMethod == PurchaseReturnMethods.Cash && _rtTreasuryId is null))
        {
            throw new ValidationAppException("validation.required_fields");
        }
        if (lines.Any(l => l.Quantity > l.ReturnableQty))
        {
            throw new ValidationAppException("validation.return_quantity_exceeds");
        }
        await PurchaseReturns.CreateAsync(Actor!, new PurchaseReturnInput
        {
            BranchId = branchId,
            DocDate = _rtDate.Value.Date,
            SupplierId = _rtSupplier.Id,
            SourceType = _rtSourceType,
            OriginalDocumentId = RtIsExpenseSource ? null : _rtInvoice?.Id,
            OperatingExpenseId = RtIsExpenseSource ? _rtExpense?.ExpenseId : null,
            ReturnMethod = _rtMethod,
            TreasuryId = _rtMethod == PurchaseReturnMethods.Cash ? _rtTreasuryId : null,
            Notes = _rtNotes,
            Lines = lines.Select(l => new PurchaseReturnLineInput
            {
                OriginalLineId = l.OriginalLineId,
                OperatingExpenseLineId = l.OperatingExpenseLineId,
                ItemId = l.ItemId, UnitId = l.UnitId, WarehouseId = l.WarehouseId,
                Quantity = l.Quantity, UnitPrice = l.UnitPrice,
                SourceType = _rtSourceType
            }).ToList()
        });
    });

    // ---------- سداد مصروف آجل ----------
    private DeferredExpenseOption? _dpExpense;
    private IReadOnlyList<DeferredExpenseOption> _dpOptions =
        Array.Empty<DeferredExpenseOption>();
    private decimal _dpAmount;
    private Guid? _dpTreasuryId;
    private string? _dpNotes;

    /// <summary>الحد الأعلى لخلية قيمة السداد هو المستحق على المصروف
    /// المختار، وحارس الشاشة يمنع التسجيل فوقه قبل الوصول للسيرفر
    /// الذي يرفضه بدوره، بخلاف حارس نقد الخزينة المتاح.</summary>
    private decimal DeferredAmountMax => _dpExpense?.DueAmount ?? decimal.MaxValue;

    private bool DeferredAmountExceedsDue => _dpExpense is not null
        && Math.Round(_dpAmount, 2, MidpointRounding.AwayFromZero)
           > Math.Round(_dpExpense.DueAmount, 2, MidpointRounding.AwayFromZero);

    private string? DeferredAmountError => DeferredAmountExceedsDue
        ? T.T("validation.deferred_payment_exceeds_due")
            .Replace("{amount}", _dpAmount.ToString("N2"))
            .Replace("{due}", _dpExpense!.DueAmount.ToString("N2"))
        : null;

    /// <summary>تسمية خيار الآجل في القائمة: المستند وفرعه والمورد
    /// والصنف والمستحق، والقائمة من الفروع المختارة (0342).</summary>
    private string DeferredLabel(DeferredExpenseOption? option) =>
        option is null ? ""
        : $"{(option.IsDraft
                ? $"{T.T("accounting.status_draft")} {option.DocDate:yyyy-MM-dd}"
                : option.DocNo)} — {option.BranchName} — {option.SupplierName}"
          + (string.IsNullOrWhiteSpace(option.ItemName)
              ? "" : $" — {option.ItemName}")
          + $" — {option.DueAmount:N2}";

    /// <summary>بحث بالكتابة في قائمة الآجل بالمستند أو الفرع أو المورد
    /// أو الصنف أو البيان.</summary>
    private Task<IEnumerable<DeferredExpenseOption>> SearchDeferredOptions(
        string? text, CancellationToken ct)
    {
        IEnumerable<DeferredExpenseOption> options = _dpOptions;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var term = text.Trim();
            options = options.Where(o =>
                DeferredLabel(o).Contains(term,
                    StringComparison.OrdinalIgnoreCase)
                || (o.Description?.Contains(term,
                    StringComparison.OrdinalIgnoreCase) ?? false));
        }
        return Task.FromResult(options);
    }

    /// <summary>قائمة المصروفات الآجلة غير المسددة للاختيار منها.</summary>
    private async Task LoadDeferredOptionsAsync()
    {
        _dpOptions = await Expenses.ListDeferredAsync(Actor!, null, 200,
            selectedBranchIds: SelectedFilterBranches(_filterBranchIds, _branches));
        var defaultId = CellDefaultGuid(BuiltinExpenseButtons.DeferredPayment,
            "expense");
        if (_dpExpense is null && defaultId is { } id
            && _dpOptions.Any(o => o.Id == id))
            await OnDeferredChanged(_dpOptions.First(o => o.Id == id));
    }

    // سطر المعلومات يتملى آلياً من المصروف المختار وللقراءة فقط؛
    // الافتراضي المضبوط يظهر قبل الاختيار فقط ولا يغطي فراغ قيمة فعلية.
    private string DpInfo(string cell, string? actual) =>
        _dpExpense is not null
            ? (!string.IsNullOrWhiteSpace(actual) ? actual : "—")
            : CellDefault(BuiltinExpenseButtons.DeferredPayment, cell) ?? "—";

    private async Task OnDeferredChanged(DeferredExpenseOption? option)
    {
        _dpExpense = option is null
            ? null
            : await Expenses.GetDeferredAsync(Actor!, option.Id);
        if (_dpExpense is null) return;
        _dpAmount = CellDefaultDecimal(BuiltinExpenseButtons.DeferredPayment,
                        "amount") ?? _dpExpense.DueAmount;
        _inTreasuries = await Lookup.TreasuriesAsync(Actor!, _dpExpense.BranchId);
        if (_dpTreasuryId is null
            || _inTreasuries.All(t => t.Id != _dpTreasuryId))
            _dpTreasuryId = CellDefaultGuid(BuiltinExpenseButtons.DeferredPayment,
                                "treasury")
                            ?? _inTreasuries.FirstOrDefault()?.Id;
    }

    private async Task AddDeferredInlineAsync()
    {
        if (_busy) return;
        var key = BuiltinExpenseButtons.DeferredPayment;
        if ((CellVisible(key, "expense") && _dpExpense is null)
            || (CellVisible(key, "treasury") && _dpTreasuryId is null)
            || (CellVisible(key, "amount") && _dpAmount <= 0))
        {
            InlineError("validation.deferred_payment_amount");
            return;
        }
        if (DeferredAmountExceedsDue)
        {
            _inlineError = DeferredAmountError;
            return;
        }
        _busy = true;
        _inlineError = null;
        try
        {
            var expenseId = _dpExpense?.Id ?? Guid.Empty;
            await Expenses.PayDeferredAsync(Actor!, new OperatingExpensePaymentInput
            {
                ExpenseId = expenseId,
                TreasuryId = _dpTreasuryId ?? Guid.Empty,
                Amount = _dpAmount, DocDate = DateTime.Today, Notes = _dpNotes
            });
            await LoadRowsAsync();
            await LoadDeferredOptionsAsync();
            var refreshed = expenseId == Guid.Empty ? null
                : await Expenses.GetDeferredAsync(Actor!, expenseId);
            if (refreshed is { DueAmount: > 0 })
            {
                _dpExpense = refreshed;
                _dpAmount = refreshed.DueAmount;
                _dpNotes = CellDefault(BuiltinExpenseButtons.DeferredPayment,
                    "notes");
            }
            else
            {
                ResetInline(InlineKind.Deferred);
            }
            ShowSuccess("expenses.saved");
        }
        catch (AppException ex)
        {
            _inlineError = ErrorText.Of(T, ex);
        }
        finally
        {
            _busy = false;
            await InvokeAsync(StateHasChanged);
        }
    }
}
