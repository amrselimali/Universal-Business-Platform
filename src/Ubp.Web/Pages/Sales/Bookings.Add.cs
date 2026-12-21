using MudBlazor;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// إضافة حجز الموعد ظاهرة في الشاشة نفسها بنفس منطق إضافة متابعة العملاء:
/// خلايا إدخال وزر «إضافة» بجانبها في نفس السطر. الصنف اختياري: بلا صنف
/// يُحفظ الموعد بلا بنود ويبقى في شاشة حجز موعد فقط.
/// </summary>
public partial class Bookings
{
    private Guid _addBranchId;
    private Partner? _addCustomer;
    private DateTime? _addDate;
    private TimeSpan? _addFrom = new(10, 0, 0);
    private TimeSpan? _addTo = new(10, 30, 0);
    private Guid? _addEmployeeId;
    private Guid? _addItemId;
    private string? _addNotes;
    private bool _addBusy;
    private IReadOnlyList<Employee> _addEmployees = Array.Empty<Employee>();
    private IReadOnlyList<ItemOption> _addItems = Array.Empty<ItemOption>();
    private IReadOnlyList<Warehouse> _addWarehouses = Array.Empty<Warehouse>();

    private async Task LoadAddOptionsAsync()
    {
        _addBranchId = _branchIds.Count == 1 ? _branchIds.First()
            : _branches.FirstOrDefault()?.Id ?? Guid.Empty;
        _addDate ??= Fmt.Today;
        if (!Can(Ubp.Core.Security.ActionCodes.Create)) return;
        _addEmployees = await MasterData.EmployeeOptionsAsync(Actor!);
        _addItems = await Lookup.ItemsAsync(Actor!, null, 100, true);
        _addWarehouses = await Lookup.WarehousesAsync(Actor!);
    }

    private async Task<IEnumerable<Partner>> SearchAddCustomers(string? search,
        CancellationToken ct) =>
        await Lookup.PartnersAsync(Actor!, PartnerKind.Customer, search, ct, _addBranchId);

    private static string AddCustomerLabel(Partner? customer)
    {
        if (customer is null) return "";
        var label = $"{customer.Code} — {customer.NameAr}";
        if (!string.IsNullOrWhiteSpace(customer.Phone)) label += $" — {customer.Phone}";
        return label;
    }

    private async Task AddAsync() => await RunAsync(async () =>
    {
        if (_addBranchId == Guid.Empty || _addCustomer is null || _addDate is null ||
            _addFrom is null || _addTo is null || _addTo <= _addFrom)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        var item = _addItems.FirstOrDefault(i => i.Id == _addItemId);
        var warehouseId = _addWarehouses.FirstOrDefault()?.Id ?? Guid.Empty;
        if (item is not null && warehouseId == Guid.Empty)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }

        _addBusy = true;
        try
        {
            var input = new BookingInput
            {
                BranchId = _addBranchId,
                CustomerId = _addCustomer.Id,
                BookingDate = _addDate.Value.Date,
                // التكوين بتوقيت الإعدادات كما في حوار الحجز.
                StartsAt = Fmt.At(_addDate.Value, _addFrom.Value),
                EndsAt = Fmt.At(_addDate.Value, _addTo.Value),
                AssignedEmployeeId = _addEmployeeId,
                Notes = _addNotes
            };
            if (item is null)
            {
                // بلا صنف: موعد بلا بنود، لا يدخل الخدمات المحجوزة أو رصيد العميل.
                await BookingApi.CreateSessionAsync(Actor!, input);
            }
            else
            {
                input.Lines.Add(new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId,
                    WarehouseId = warehouseId, Quantity = 1, UnitPrice = 0
                });
                await BookingApi.CreateAsync(Actor!, input);
            }

            // بعد التسجيل: تفريغ العميل والصنف والملاحظات، وبقاء الفرع والتاريخ والوقت.
            _addCustomer = null;
            _addItemId = null;
            _addNotes = null;
            await _table.ReloadServerData();
            ShowSuccess("common.saved");
        }
        finally { _addBusy = false; }
    });
}
