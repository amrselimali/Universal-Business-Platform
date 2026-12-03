using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;
using Ubp.Web.Components.Shared;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Pos;

public partial class Terminal : SecurePageBase
{
    private sealed class CartLine
    {
        public Guid ItemId { get; set; }
        public Guid UnitId { get; set; }
        public string Name { get; set; } = "";
        public string ItemType { get; set; } = "GOODS";
        public string ExecutionMode { get; set; } = ItemExecutionModes.Reserved;
        public bool IsDirect => ItemExecutionModes.IsDirect(ExecutionMode);
        public decimal Quantity { get; set; } = 1;
        public decimal UnitPrice { get; set; }
        /// <summary>الكمية مقرّبة لمنزلتين، وسعر الوحدة يُستخدم بدقة تصل إلى 9 منازل.</summary>
        public decimal Qty2 => Math.Round(Quantity, 2, MidpointRounding.AwayFromZero);
        public decimal Price9 => Math.Round(UnitPrice, 9, MidpointRounding.AwayFromZero);
        public decimal TaxRate { get; set; }
        public bool PriceIncludesTax { get; set; }
        /// <summary>normal / gift / treatment — 0084.</summary>
        public string OperationType { get; set; } = ServiceOperationTypes.Normal;
        public Guid? EmployeeId { get; set; }
        public bool IsTreatment => OperationType == ServiceOperationTypes.Treatment;

        // العرض والتقريب النهائي بمنزلتين، لكن الضرب يستخدم سعر الوحدة الكامل (حتى 9 منازل).
        public decimal Gross => Math.Round(Qty2 * Price9, 2,
            MidpointRounding.AwayFromZero);
        public decimal Net => PriceIncludesTax && TaxRate > 0
            ? Math.Round(Gross / (1 + TaxRate / 100m), 2, MidpointRounding.AwayFromZero)
            : Gross;
        public decimal Tax => TaxRate <= 0 ? 0m
            : PriceIncludesTax
                ? Math.Round(Gross - Net, 2, MidpointRounding.AwayFromZero)
                : Math.Round(Net * TaxRate / 100m, 2, MidpointRounding.AwayFromZero);
        public decimal Total => Math.Round(Net + Tax, 2, MidpointRounding.AwayFromZero);

        /// <summary>
        /// تسجيل «الإجمالي» مباشرة (شامل الضريبة): يُشتق سعر الوحدة منه — الإجمالي ÷ الكمية،
        /// ومقسومًا على (1 + نسبة الضريبة) عندما تُضاف الضريبة على السعر لا تكون داخله — 0221.
        /// وبذلك يبقى السعر هو المصدر المرسَل للخادم ويُنتج نفس الإجمالي المُدخل.
        /// </summary>
        public void SetTotal(decimal total)
        {
            UnitPrice = PosPricing.PriceFromTotal(total, Qty2, TaxRate, PriceIncludesTax);
        }
    }

    private sealed class PaymentModel
    {
        public Guid TreasuryId { get; set; }
        /// <summary>طريقة السداد المكوَّدة اللي اتضغط زرها (null = أول طريقة افتراضية للخزينة).</summary>
        public Guid? TreasuryMethodId { get; set; }
        public decimal Total { get; set; }
        public decimal Fee { get; set; }
        public decimal Collected => Math.Max(Total - Fee, 0);
    }

    /// <summary>زر طريقة سداد مولَّد من الطرق/الخزائن المكوَّدة (مش أزرار ثابتة).</summary>
    private sealed record PaymentButton(string Name, string MethodType, Guid TreasuryId, Guid? MethodId);

    private Guid _branchId;
    private Guid _customerId;
    private string? _customerName;
    private bool _advanceAllowed;
    /// <summary>رقم الإيصال المطبوع: رقم سند القبض الناتج (أو رقم الحجز كبديل) — من الإيصال المحفوظ المعروض تحت الفاتورة.</summary>
    private string ReceiptNo =>
        _lastReceipt?.Vouchers.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v.VoucherNo))?.VoucherNo
        ?? _lastReceipt?.BookingNo ?? "—";

    /// <summary>
    /// عنوان الفاتورة: «الفاتورة #رقم الإيصال» بعد التسجيل، و«الفاتورة» بس قبلها —
    /// مفيش رقم فاتورة متاح قبل الحفظ.
    /// </summary>
    private string InvoiceTitle => _receipt is not null && ReceiptNo != "—"
        ? $"{T.T("sales.invoice")} #{ReceiptNo}"
        : T.T("sales.invoice");
    private string? _customerPhone;
    private string? _customerSearch;
    private Guid _warehouseId;
    private Guid _treasuryId;
    private DateTime? _expiryDate;
    private string? _bookingNotes;
    private string? _search;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private IReadOnlyList<Partner> _customers = Array.Empty<Partner>();
    private IReadOnlyList<Warehouse> _warehouses = Array.Empty<Warehouse>();
    private IReadOnlyList<ItemOption> _products = Array.Empty<ItemOption>();
    private IReadOnlyList<ItemCategory> _itemCategories = Array.Empty<ItemCategory>();
    private Guid? _categoryFilter;

    private string BranchLabel(Guid id) =>
        _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    /// <summary>
    /// تصنيفات الأصناف كما هي مكوَّدة في شاشة تصنيفات الأصناف (النشِطة)، وليس
    /// مستخلصةً من الأصناف المحمَّلة — وإلا اختفت تصنيفات أصنافها خارج أول دفعة تحميل.
    /// </summary>
    private IReadOnlyList<ItemCategory> Categories => _itemCategories;

    /// <summary>الأصناف المعروضة كبوكسات: كل الأصناف أو أصناف التصنيف المحدد فقط.</summary>
    private IReadOnlyList<ItemOption> VisibleProducts => _products
        .Where(p => _categoryFilter is null || p.CategoryId == _categoryFilter)
        .OrderBy(p => p.CategoryId).ThenBy(p => p.NameAr).ToList();

    private async Task SelectCategory(Guid? categoryId)
    {
        _categoryFilter = categoryId;
        await SearchAsync();
    }
    private IReadOnlyList<TreasuryModel> _treasuries = Array.Empty<TreasuryModel>();
    private IReadOnlyList<TreasuryMethod> _methods = Array.Empty<TreasuryMethod>();
    private Partner? _selectedCustomer;
    private bool _detailsExpanded;
    private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
    private List<CartLine> _cart = new();
    private List<PaymentModel> _payments = new();
    private List<CartLine> _lastLines = new();
    private decimal _lastNet;
    private PosReceipt? _receipt;
    /// <summary>الإيصال المحفوظ المعروض تحت الفاتورة للطباعة والواتساب — يبقى بعد إعادة ضبط الشاشة.</summary>
    private PosReceipt? _lastReceipt;
    /// <summary>تليفون عميل الإيصال المحفوظ — لرابط الواتساب بعد مسح العميل من الشاشة.</summary>
    private string? _lastCustomerPhone;
    private bool _busy;

    private decimal Net => _cart.Sum(l => l.Net);
    private decimal Tax => _cart.Sum(l => l.Tax);
    private decimal Total => Math.Round(Net + Tax, 2, MidpointRounding.AwayFromZero);
    private decimal Fees => Math.Round(_payments.Sum(p => p.Fee), 2,
        MidpointRounding.AwayFromZero);
    private decimal GrandTotal => Math.Round(Total + Fees, 2, MidpointRounding.AwayFromZero);
    private decimal Paid => Math.Round(_payments.Sum(p => p.Total), 2,
        MidpointRounding.AwayFromZero);
    private decimal Remaining => Math.Max(Math.Round(GrandTotal - Paid, 2,
        MidpointRounding.AwayFromZero), 0);

    private string? WhatsAppUrl
    {
        get
        {
            if (_lastReceipt is null) return null;
            var phone = PhoneNumberFormatter.ToWhatsApp(_lastCustomerPhone);
            if (phone is null) return null;

            var text = $"إيصال بيع {_lastReceipt.BookingNo} — الإجمالي {_lastReceipt.Total:N2} — " +
                       $"الضريبة {_lastReceipt.TaxTotal:N2} — المدفوع {_lastReceipt.Paid:N2}";
            return $"https://wa.me/{phone}?text={Uri.EscapeDataString(text)}";
        }
    }

    protected override string ScreenCode => ScreenCodes.PosTerminal;

    protected override async Task OnLoadAsync()
    {
        // التواريخ بتوقيت الإعدادات (الحاوية UTC) — لا DateTime.Today.
        _expiryDate ??= Fmt.Today.AddMonths(6);
        _branches = await Branches.OptionsAsync(Actor!);
        _branchId = Actor!.CurrentBranchId ?? _branches.FirstOrDefault()?.Id ?? Guid.Empty;
        _employees = await MasterData.EmployeeOptionsAsync(Actor!);
        await LoadCategoriesAsync();
        await SearchCustomersAsync();
        await LoadBranchAsync();
    }

    /// <summary>تحميل كل تصنيفات الأصناف النشِطة من شاشة التصنيفات لعرضها كأزرار في نقطة البيع.</summary>
    private async Task LoadCategoriesAsync()
    {
        _itemCategories = await Lookup.ItemCategoriesAsync(Actor!);
        if (_categoryFilter is { } selected && _itemCategories.All(c => c.Id != selected))
            _categoryFilter = null;
    }

    private async Task LoadBranchAsync()
    {
        _warehouses = await Lookup.WarehousesAsync(Actor!);
        if (BranchWarehouses.All(w => w.Id != _warehouseId))
            _warehouseId = BranchWarehouses.FirstOrDefault()?.Id ?? Guid.Empty;
        await LoadTreasuriesAsync();
        await SearchAsync();
    }

    /// <summary>كل الخزائن النشطة للفرع، ومع غيابها يعرض كل الخزائن النشطة للمدير الأعلى.</summary>
    private async Task LoadTreasuriesAsync()
    {
        var treasuries = (await Lookup.TreasuriesAsync(Actor!, _branchId))
            .Where(t => t.IsActive).ToList();
        if (treasuries.Count == 0 && Actor!.IsSuperAdmin)
        {
            treasuries = (await Lookup.TreasuriesAsync(Actor, null))
                .Where(t => t.IsActive).ToList();
        }
        _treasuries = treasuries;
        _treasuryId = treasuries.FirstOrDefault()?.Id ?? Guid.Empty;
        var methodsBranch = _branchId != Guid.Empty
            ? _branchId
            : treasuries.FirstOrDefault()?.BranchId ?? Guid.Empty;
        _methods = methodsBranch == Guid.Empty
            ? Array.Empty<TreasuryMethod>()
            : await Lookup.TreasuryMethodsAsync(Actor!, methodsBranch);
    }

    private string TreasuryLabel(Guid id)
    {
        var treasury = _treasuries.FirstOrDefault(t => t.Id == id);
        return treasury is null ? "—" : treasury.NameAr;
    }

    /// <summary>
    /// أحدث اسم للخزينة صاحبة الطريقة — من الاستعلام نفسه (t.name_ar AS TreasuryName)،
    /// ولو فاضي يرجع لقائمة الخزائن المحمَّلة، وأخيراً لاسم الطريقة المخزَّن.
    /// اسم الطريقة الافتراضية (DEFAULT) نسخة من اسم الخزينة وقت إنشائها وقد يكون قديماً
    /// (مثل «CASH» بعد إعادة تسمية الخزينة)، فلا يُعتمد عليه في العرض.
    /// </summary>
    private string TreasuryCurrentName(TreasuryMethod method)
    {
        if (!string.IsNullOrWhiteSpace(method.TreasuryName)) return method.TreasuryName.Trim();
        var treasury = _treasuries.FirstOrDefault(t => t.Id == method.TreasuryId);
        if (treasury is not null && !string.IsNullOrWhiteSpace(treasury.NameAr))
            return treasury.NameAr.Trim();
        return (method.NameAr ?? "").Trim();
    }

    /// <summary>
    /// أزرار طرق السداد مولَّدة من الطرق المكوَّدة للفرع (_methods)؛ ولو مفيش طرق مكوَّدة،
    /// زر لكل خزينة نشطة — مفيش أسماء طرق ثابتة مكتوبة في الشاشة.
    /// زر واحد لكل خزينة، والتسمية هي أحدث اسم للخزينة نفسها (من treasuries.name_ar)،
    /// مش اسم الطريقة المخزَّن — لأن اسم الطريقة الافتراضية (DEFAULT) نسخة من اسم
    /// الخزينة وقت إنشائها (0093) وقد يبقى قديماً بعد إعادة تسمية الخزينة (مثل «CASH»).
    /// الطريقة المختارة لكل خزينة هي الافتراضية (DEFAULT) إن وُجدت، وإلا أول طريقة
    /// بالترتيب الحالي (t.code ثم m.code). خزينتان مختلفتان بنفس الاسم الحالي يظهران
    /// بزرين منفصلين بنفس التسمية (غموض من البيانات نفسها، لا يُدمجان ولا يُخفى).
    /// القائمة الكاملة _methods بتفضل زي ما هي لسطور السداد والتسميات.
    /// </summary>
    private IReadOnlyList<PaymentButton> PaymentButtons => _methods.Count > 0
        ? _methods
            .GroupBy(m => m.TreasuryId)
            .Select(g => g.OrderByDescending(m => m.Code == "DEFAULT").First())
            .Select(m => new PaymentButton(TreasuryCurrentName(m), m.MethodType, m.TreasuryId, m.Id)).ToList()
        : _treasuries
            .Select(t => new PaymentButton(t.NameAr, t.TreasuryType, t.Id, null)).ToList();

    private static Color MethodColor(string methodType) => methodType switch
    {
        PaymentMethodTypes.Cash => Color.Success,
        PaymentMethodTypes.Card => Color.Info,
        PaymentMethodTypes.Wallet => Color.Warning,
        PaymentMethodTypes.Cheque => Color.Secondary,
        PaymentMethodTypes.Transfer => Color.Primary,
        TreasuryTypes.Bank => Color.Info,
        _ => Color.Primary
    };

    /// <summary>اسم طريقة السداد اللي يبدأ بيها سطر السداد (من غير أي «إجمالي» تحتها).
    /// متسق مع الزر: لو الطريقة هي الافتراضية (DEFAULT) للخزينة — واسمها نسخة قديمة من
    /// اسم الخزينة — يظهر أحدث اسم للخزينة. الطريقة المكوَّدة يدوياً باسم مميز مختلف
    /// عن اسم خزينتها تحتفظ باسمها، لأنه اسم اختاره المستخدم للطريقة نفسها مش نسخة
    /// من اسم الخزينة.</summary>
    private string PaymentMethodLabel(PaymentModel payment)
    {
        if (payment.TreasuryMethodId is { } methodId)
        {
            var method = _methods.FirstOrDefault(m => m.Id == methodId);
            if (method is not null)
            {
                if (method.Code == "DEFAULT") return TreasuryCurrentName(method);
                return method.NameAr;
            }
        }
        return TreasuryLabel(payment.TreasuryId);
    }

    private async Task SearchAsync()
    {
        // أصناف التصنيف المحدد (أو الكل) تُحمَّل من الخادم؛ حتى 500 صنف لكل عرض.
        _products = await Lookup.ItemsAsync(Actor!, _search, 500, true, _categoryFilter, _branchId);
    }

    private static decimal PriceOf(ItemOption product) => product.DefaultPrice;

    private async Task SearchCustomersAsync()
    {
        _customers = await Lookup.PartnersAsync(Actor!, PartnerKind.Customer, _customerSearch,
            branchId: _branchId);
        // العميل يبدأ فارغًا في نقطة البيع (لا اختيار تلقائي لأول عميل).
        if (_customerId != Guid.Empty && _customers.All(c => c.Id != _customerId))
            await OnCustomerChanged(Guid.Empty);
        StateHasChanged();
    }

    /// <summary>بحث خلية العميل المدمجة (MudAutocomplete): نفس بحث العملاء الحالي.</summary>
    private async Task<IEnumerable<Partner>> SearchCustomersForAutocomplete(string? search, CancellationToken ct)
    {
        _customerSearch = search;
        return await Lookup.PartnersAsync(Actor!, PartnerKind.Customer, search, ct, _branchId);
    }

    private static string CustomerLabel(Partner? customer)
    {
        if (customer is null) return "";
        var label = $"{customer.Code} — {customer.NameAr}";
        if (!string.IsNullOrWhiteSpace(customer.Phone)) label += $" — {customer.Phone}";
        return label;
    }

    private async Task OnCustomerPickedAsync(Partner? customer)
    {
        _selectedCustomer = customer;
        if (customer is null)
        {
            await OnCustomerChanged(Guid.Empty);
            return;
        }
        _customerId = customer.Id;
        _customerName = customer.NameAr;
        _customerPhone = customer.WhatsAppPhone ?? customer.Phone ?? customer.Phone2;
        // تحديث الخزائن (طرق الدفع) المكوَّدة في شاشة الخزائن عند اختيار العميل.
        if (_branchId != Guid.Empty)
        {
            await LoadTreasuriesAsync();
            _advanceAllowed = await Collections.CanTakeAdvanceAsync(Actor!, _branchId, _customerId);
        }
        else _advanceAllowed = false;
        StateHasChanged();
    }

    /// <summary>زر «تغيير»: يرجّع خلية العميل لوضع البحث.</summary>
    private async Task ClearCustomerAsync()
    {
        _selectedCustomer = null;
        _customerSearch = "";
        await OnCustomerChanged(Guid.Empty);
    }

    private async Task OnCustomerChanged(Guid customerId)
    {
        _customerId = customerId;
        var customer = _customers.FirstOrDefault(c => c.Id == customerId);
        _customerName = customer?.NameAr;
        _customerPhone = customer?.WhatsAppPhone ?? customer?.Phone ?? customer?.Phone2;

        // تحديث الخزائن (طرق الدفع) المكوَّدة في شاشة الخزائن عند اختيار العميل.
        if (_branchId != Guid.Empty)
        {
            await LoadTreasuriesAsync();
            _advanceAllowed = await Collections.CanTakeAdvanceAsync(Actor!, _branchId,
                customerId);
        }
        else _advanceAllowed = false;
        StateHasChanged();
    }

    private IReadOnlyList<Warehouse> BranchWarehouses => _branchId == Guid.Empty
        ? _warehouses
        : _warehouses.Where(w => w.BranchIds.Count == 0 || w.BranchIds.Contains(_branchId))
            .ToList();

    private Task OnWarehouseChanged(Guid value)
    {
        _warehouseId = value;
        return Task.CompletedTask;
    }

    private async Task OnBranchChanged(Guid value)
    {
        _branchId = value;
        _cart.Clear();
        _customerId = Guid.Empty;
        _customerName = null;
        // خلية العميل ترجع للوضع الافتراضي الفارغ: مسح العميل المختار نفسه
        // (المربوط بالـ MudAutocomplete) مش الـ id بس — وإلا يفضل الاسم القديم معروضًا.
        _selectedCustomer = null;
        _customerSearch = "";
        _customerPhone = null;
        _advanceAllowed = false;
        await LoadBranchAsync();
        await SearchCustomersAsync();
        StateHasChanged();
    }

    private void AddToCart(ItemOption product)
    {
        var line = _cart.FirstOrDefault(l => l.ItemId == product.Id);
        if (line is null)
        {
            _cart.Add(new CartLine
            {
                ItemId = product.Id, UnitId = product.BaseUnitId, Name = product.NameAr,
                ItemType = product.ItemType, ExecutionMode = product.ExecutionMode,
                UnitPrice = product.DefaultPrice,
                TaxRate = product.TaxRate, PriceIncludesTax = product.PriceIncludesTax
            });
        }
        else line.Quantity += 1;
        StateHasChanged();
    }

    /// <summary>
    /// إدخال «الإجمالي» مباشرة من السلة: يُحسب سعر الوحدة = الإجمالي ÷ الكمية تلقائيًا؛
    /// وإدخال «السعر» يُعيد حساب الإجمالي = السعر × الكمية — 0221.
    /// </summary>
    private void SetLineTotal(CartLine line, decimal total)
    {
        line.SetTotal(total);
        StateHasChanged();
    }

    /// <summary>تغيير نوع عملية السطر: الهدية بلا قيمة، والعلاجية تشترط موظفًا — 0084.</summary>
    private void SetOperation(CartLine line, string value)
    {
        line.OperationType = ServiceOperationTypes.Normalize(value);
        if (line.OperationType == ServiceOperationTypes.Gift) line.UnitPrice = 0;
        if (line.OperationType != ServiceOperationTypes.Treatment) line.EmployeeId = null;
        StateHasChanged();
    }

    /// <summary>
    /// العمولة داخل «إجمالي المدفوع بالطريقة» بنفس معادلة الخادم
    /// <see cref="TreasuryFeeRules.CollectionFee"/>، فيتطابق المعروض مع المرحَّل.
    /// </summary>
    private decimal FeeOf(PaymentModel payment)
    {
        var treasury = _treasuries.FirstOrDefault(t => t.Id == payment.TreasuryId);
        return treasury is null ? 0m
            : TreasuryFeeRules.CollectionFee(payment.Total, treasury.CollectionFeePercent);
    }

    private void SetTotal(PaymentModel payment, decimal total)
    {
        payment.Total = Math.Max(total, 0);
        payment.Fee = FeeOf(payment);
        StateHasChanged();
    }

    private void PickTreasury(PaymentModel payment, Guid treasuryId)
    {
        payment.TreasuryId = treasuryId;
        payment.Fee = FeeOf(payment);
        StateHasChanged();
    }

    private void AddPayment()
    {
        var treasury = _treasuries.FirstOrDefault();
        if (treasury is null)
        {
            Snackbar.Add(T.T("pos.no_treasuries"), Severity.Warning);
            return;
        }
        AddPaymentFor(treasury, null);
    }

    /// <summary>سطر سداد من زر طريقة السداد اللي اتضغط: نفس حساب AddPayment() بس بخزينة الطريقة.</summary>
    private void AddPaymentForMethod(PaymentButton button)
    {
        var treasury = _treasuries.FirstOrDefault(t => t.Id == button.TreasuryId);
        if (treasury is null)
        {
            Snackbar.Add(T.T("pos.no_treasuries"), Severity.Warning);
            return;
        }
        AddPaymentFor(treasury, button.MethodId);
    }

    private void AddPaymentFor(TreasuryModel treasury, Guid? methodId)
    {
        var remaining = Math.Max(Total - _payments.Sum(p => p.Collected), 0);
        var fee = Math.Round(remaining * treasury.CollectionFeePercent / 100m,
            2, MidpointRounding.AwayFromZero);
        _payments.Add(new PaymentModel
        {
            TreasuryId = treasury.Id,
            TreasuryMethodId = methodId,
            Total = Math.Round(remaining + fee, 2, MidpointRounding.AwayFromZero), Fee = fee
        });
        StateHasChanged();
    }

    /// <summary>الطريقة الداخلية للخزينة (تُستخدم في سطور السند تلقائياً) — 0093.</summary>
    private Guid DefaultMethodIdOf(Guid treasuryId) =>
        _methods.Where(m => m.TreasuryId == treasuryId)
            .OrderByDescending(m => m.Code == "DEFAULT")
            .Select(m => m.Id)
            .FirstOrDefault();

    private async Task OpenAdvanceAsync()
    {
        if (_customerId == Guid.Empty || _branchId == Guid.Empty) return;
        if (_treasuries.Count == 0)
        {
            Snackbar.Add(T.T("pos.no_collection_methods"), Severity.Warning);
            return;
        }
        var dialog = await Dialogs.ShowAsync<AdvancePaymentDialog>("دفعة مقدمة",
            new DialogParameters
            {
                ["BranchId"] = _branchId, ["CustomerId"] = _customerId,
                ["CustomerName"] = _customerName, ["Treasuries"] = _treasuries
            });
        if ((await dialog.Result) is { Canceled: false, Data: AdvancePaymentResult advance })
        {
            ShowSuccess("common.saved");
            // الإيصال يظهر على الشاشة فور التسجيل (عرض/طباعة) مثل الإيصال العادي.
            await Dialogs.ShowAsync<ViewReceiptDialog>(T.T("pos.advance_receipt"),
                new DialogParameters { ["VoucherId"] = advance.VoucherId },
                new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
            StateHasChanged();
        }
    }

    private async Task CollectBookingsAsync()
    {
        if (_customerId == Guid.Empty || _branchId == Guid.Empty) return;
        // لا شفت مفتوح => رسالة واضحة بدلاً من نافذة تظل تحمّل بلا بيانات.
        if (!await Collections.HasOpenShiftAsync(Actor!, _branchId))
        {
            Snackbar.Add(T.T("pos.open_shift_first"), Severity.Warning);
            return;
        }
        if (_treasuries.Count == 0)
        {
            Snackbar.Add(T.T("pos.no_collection_methods"), Severity.Warning);
            return;
        }

        var dialog = await Dialogs.ShowAsync<CollectBookingsDialog>(T.T("pos.collect_title"),
            new DialogParameters
            {
                ["BranchId"] = _branchId, ["CustomerId"] = _customerId,
                ["CustomerName"] = _customerName, ["Treasuries"] = _treasuries
            });
        if ((await dialog.Result) is { Canceled: false }) StateHasChanged();
    }

    private Task CheckoutAsync() => CheckoutCoreAsync(sendWhatsApp: false);

    private Task CheckoutAndSendAsync() => CheckoutCoreAsync(sendWhatsApp: true);

    /// <summary>تحويل خدمات/جلسات من العميل الحالي إلى عميل آخر (مسودة تُرحَّل من المراجعة).</summary>
    private async Task OpenTransferAsync()
    {
        if (_branchId == Guid.Empty || _customerId == Guid.Empty) return;
        var dialog = await Dialogs.ShowAsync<CustomerServiceTransferDialog>(
            "تحويل خدمات بين العملاء", new DialogParameters
            {
                ["BranchId"] = _branchId, ["FromCustomerId"] = _customerId
            });
        if ((await dialog.Result) is { Canceled: false }) StateHasChanged();
    }

    /// <summary>ترحيل مسودة: إيصالات القبض تُحفظ مسودات بلا أي أثر على الحسابات.</summary>
    private Task DraftAsync() => CheckoutCoreAsync(sendWhatsApp: false, draftOnly: true);

    private async Task CheckoutCoreAsync(bool sendWhatsApp, bool draftOnly = false) =>
        await RunAsync(async () =>
    {
        if (_customerId == Guid.Empty || _branchId == Guid.Empty || _cart.Count == 0 ||
            _expiryDate is null)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        if (_payments.Sum(p => p.Collected) > Total)
        {
            Snackbar.Add(T.T("validation.pos_payment_exceeds_total"), Severity.Warning);
            return;
        }

        _busy = true;
        try
        {
            _lastLines = _cart.ToList();
            _lastNet = Net;
            _receipt = await Pos.CheckoutAsync(Actor!, new PosCheckoutInput
            {
                BranchId = _branchId, CustomerId = _customerId, WarehouseId = _warehouseId,
                DocDate = Fmt.Today, DraftOnly = draftOnly,
                ExpiresAt = Fmt.StartOfDay(_expiryDate.Value),
                Notes = string.IsNullOrWhiteSpace(_bookingNotes) ? null : _bookingNotes.Trim(),
                Lines = _cart.Select(l => new PosLineInput
                {
                    ItemId = l.ItemId, UnitId = l.UnitId, Quantity = l.Qty2,
                    UnitPrice = l.Price9, OperationType = l.OperationType,
                    EmployeeId = l.EmployeeId
                }).ToList(),
                Payments = _payments.Where(p => p.Total > 0).Select(p => new PosPaymentInput
                {
                    TreasuryId = p.TreasuryId,
                    TreasuryMethodId = p.TreasuryMethodId ?? DefaultMethodIdOf(p.TreasuryId),
                    Amount = p.Total
                }).ToList()
            });

            if (sendWhatsApp && _receipt is not null)
            {
                var sent = 0;
                foreach (var voucher in _receipt.Vouchers)
                    if (await Pos.SendReceiptWhatsAppAsync(Actor!, voucher.VoucherId)) sent++;
                Snackbar.Add(T.T(sent > 0 ? "pos.whatsapp_queued" : "pos.whatsapp_unavailable"),
                    sent > 0 ? Severity.Success : Severity.Warning);
            }

            // لقطة الإيصال المحفوظ قبل إعادة ضبط الشاشة — عشان يفضل ظاهر تحت الفاتورة للطباعة والواتساب.
            _lastReceipt = _receipt;
            _lastCustomerPhone = _customerPhone;

            // إعادة الشاشة للوضع الافتراضي: عميل فاضي، تاريخ انتهاء افتراضي، تفاصيل مقفولة.
            _receipt = null;
            _customerId = Guid.Empty;
            _customerName = null;
            _customerPhone = null;
            _selectedCustomer = null;
            _customerSearch = "";
            _advanceAllowed = false;
            _expiryDate = Fmt.Today.AddMonths(6);
            _detailsExpanded = false;

            _cart.Clear();
            _payments.Clear();
            _bookingNotes = null;
            await SearchAsync();
        }
        finally { _busy = false; }
    });

    private async Task PrintAsync() => await JS.InvokeVoidAsync("ubpPrint");
}
