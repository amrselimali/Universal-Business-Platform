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
        /// <summary>الصنف يشترط دكتور منفذ عند التنفيذ المباشر — 0372.</summary>
        public bool RequiresDirectExecutor { get; set; }
        public bool NeedsDirectExecutor => IsDirect && RequiresDirectExecutor;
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
    private decimal? _unallocatedAdvanceOverride;
    /// <summary>رصيد الدفعة غير المخصصة للعميل في فرع الشاشة؛ صفر = لا زر استخدام.</summary>
    private decimal _unallocatedAdvanceBalance;
    private decimal _unallocatedAdvanceUse;
    private bool _showUnallocatedAdvanceUse;
    private decimal CollectedNet => Math.Round(_payments.Sum(p => p.Collected), 2,
        MidpointRounding.AwayFromZero);
    private decimal ExcessAdvance => Math.Max(Math.Round(
        CollectedNet + _unallocatedAdvanceUse - Total, 2,
        MidpointRounding.AwayFromZero), 0);
    private decimal UnallocatedAdvance => _unallocatedAdvanceOverride ?? ExcessAdvance;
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

    /// <summary>موظفو فرع البيع المرتبطون به (أساسي أو إضافي أو شركة) لخلية الدكتور المنفذ — 0372.</summary>
    private IEnumerable<Employee> BranchEmployees => _employees.Where(e =>
        (e.BranchId is null && e.BranchIds.Length == 0)
        || e.BranchId == _branchId || e.BranchIds.Contains(_branchId));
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
    private decimal Paid => Math.Round(
        _payments.Sum(p => p.Total) + _unallocatedAdvanceUse, 2,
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
        _products = await Lookup.ItemsAsync(Actor!, _search, 500, true, _categoryFilter, _branchId, posVisibleOnly: true);
    }

    private static decimal PriceOf(ItemOption product) => product.DefaultPrice;

}
