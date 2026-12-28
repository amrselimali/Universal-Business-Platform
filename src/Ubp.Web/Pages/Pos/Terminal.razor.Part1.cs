using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Components.Shared;
using TreasuryModel = Ubp.Core.Models.Treasury;

namespace Ubp.Web.Pages.Pos;

/// <summary>جزء من Terminal — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public partial class Terminal
{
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

    /// <summary>رصيد الاستخدام لفرع الشاشة؛ يُجلب فقط لصاحب صلاحية الاستخدام.</summary>
    private async Task LoadUnallocatedAdvanceBalanceAsync()
    {
        _unallocatedAdvanceBalance = 0;
        _unallocatedAdvanceUse = 0;
        _showUnallocatedAdvanceUse = false;
        if (_customerId == Guid.Empty || _branchId == Guid.Empty ||
            !Can(ActionCodes.UnallocatedAdvanceUse)) return;
        try
        {
            _unallocatedAdvanceBalance = await Collections
                .UnallocatedAdvanceBalanceAsync(Actor!, _branchId, _customerId);
        }
        catch (AppException) { _unallocatedAdvanceBalance = 0; }
    }

    private void AddUnallocatedAdvanceUse()
    {
        _showUnallocatedAdvanceUse = true;
        _unallocatedAdvanceUse = Math.Min(_unallocatedAdvanceBalance,
            Math.Max(Total - CollectedNet, 0));
        _unallocatedAdvanceOverride = null;
        StateHasChanged();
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
        await LoadUnallocatedAdvanceBalanceAsync();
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
        await LoadUnallocatedAdvanceBalanceAsync();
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
                RequiresDirectExecutor = product.RequiresDirectExecutor,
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
        // العلاجي وصنف التنفيذ المباشر المشترط منفذًا يحتفظان بالموظف المختار — 0372.
        if (line.OperationType != ServiceOperationTypes.Treatment
            && !line.NeedsDirectExecutor) line.EmployeeId = null;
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
        _unallocatedAdvanceOverride = null;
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
        var remaining = Math.Max(
            Total - _unallocatedAdvanceUse - _payments.Sum(p => p.Collected), 0);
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
        // عميل شفت الدكتور الخارجي: نفس السلوك الحالي؛ غيره: دفعة مقدمة
        // غير مخصصة للعميل نفسه وفرع الشفت — 0358.
        var unallocated = !_advanceAllowed;
        var dialog = await Dialogs.ShowAsync<AdvancePaymentDialog>(
            unallocated ? T.T("pos.unallocated_advance") : "دفعة مقدمة",
            new DialogParameters
            {
                ["BranchId"] = _branchId, ["CustomerId"] = _customerId,
                ["CustomerName"] = _customerName, ["Treasuries"] = _treasuries,
                ["UnallocatedAdvance"] = unallocated
            });
        if ((await dialog.Result) is { Canceled: false, Data: AdvancePaymentResult advance })
        {
            ShowSuccess("common.saved");
            // الإيصال يظهر على الشاشة فور التسجيل (عرض/طباعة) مثل الإيصال العادي.
            await Dialogs.ShowAsync<ViewReceiptDialog>(
                T.T(unallocated ? "pos.unallocated_advance_receipt" : "pos.advance_receipt"),
                new DialogParameters { ["VoucherId"] = advance.VoucherId },
                new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
            await LoadUnallocatedAdvanceBalanceAsync();
            StateHasChanged();
        }
    }

    private async Task CollectBookingsAsync()
    {
        if (_customerId == Guid.Empty || _branchId == Guid.Empty) return;
        // لا شفت مفتوح => رسالة واضحة بدلاً من نافذة تظل تحمّل بلا بيانات.
        if (!await Collections.HasOpenShiftAsync(Actor!, _branchId,
                allowAdminWithoutShift: true))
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
        if ((await dialog.Result) is { Canceled: false })
        {
            await LoadUnallocatedAdvanceBalanceAsync();
            StateHasChanged();
        }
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

}
