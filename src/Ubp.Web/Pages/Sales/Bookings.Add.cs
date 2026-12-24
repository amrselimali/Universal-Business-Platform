using MudBlazor;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// إضافة حجز الموعد ظاهرة في الشاشة نفسها بنفس منطق إضافة متابعة العملاء:
/// خلايا إدخال وزر «إضافة» بجانبها في نفس السطر. بلا صنف أصلاً: يُحفظ
/// الموعد بلا بنود ويبقى في شاشة حجز موعد فقط.
/// </summary>
public partial class Bookings
{
    private Guid _addBranchId;
    private Partner? _addCustomer;
    private DateTime? _addDate;
    private TimeSpan? _addFrom = new(10, 0, 0);
    private TimeSpan? _addTo = new(10, 30, 0);
    private Guid? _addEmployeeId;
    private string? _addNotes;
    private bool _addSelfie;
    private Employee? _selfieDoctor;
    private bool _addBusy;
    private IReadOnlyList<Employee> _addEmployees = Array.Empty<Employee>();

    private async Task LoadAddOptionsAsync()
    {
        _addBranchId = _branchIds.Count == 1 ? _branchIds.First()
            : _branches.FirstOrDefault()?.Id ?? Guid.Empty;
        _addDate ??= Fmt.Today;
        if (!Can(Ubp.Core.Security.ActionCodes.Create)) return;
        _addEmployees = await MasterData.EmployeeOptionsAsync(Actor!);
        _selfieDoctor = await BookingApi.SelfieDefaultEmployeeAsync(Actor!);
    }

    // تعليم «جلسة سيلفي»: المسؤول يصبح الدكتور الافتراضي فوراً وتتقفل الخلية على التعديل.
    private void OnAddSelfieChanged(bool value)
    {
        _addSelfie = value;
        if (value && _selfieDoctor is not null) _addEmployeeId = _selfieDoctor.Id;
        else if (!value && _addEmployeeId == _selfieDoctor?.Id) _addEmployeeId = null;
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
        if (string.IsNullOrWhiteSpace(_addNotes))
        {
            Snackbar.Add(T.T("validation.booking_area_required"), Severity.Warning);
            return;
        }
        if (_addBranchId == Guid.Empty || _addCustomer is null || _addDate is null ||
            _addFrom is null || _addTo is null || _addTo <= _addFrom)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }

        _addBusy = true;
        try
        {
            // بلا صنف ولا بنود: موعد فقط، لا يدخل الخدمات المحجوزة أو رصيد العميل.
            await BookingApi.CreateSessionAsync(Actor!, new BookingInput
            {
                BranchId = _addBranchId,
                CustomerId = _addCustomer.Id,
                BookingDate = _addDate.Value.Date,
                // التكوين بتوقيت الإعدادات كما في حوار الحجز.
                StartsAt = Fmt.At(_addDate.Value, _addFrom.Value),
                EndsAt = Fmt.At(_addDate.Value, _addTo.Value),
                AssignedEmployeeId = _addEmployeeId,
                IsSelfie = _addSelfie,
                Notes = _addNotes.Trim()
            });

            // بعد التسجيل: تفريغ العميل والملاحظات، وبقاء الفرع والتاريخ والوقت.
            _addCustomer = null;
            _addNotes = null;
            if (_addSelfie) _addEmployeeId = null;
            _addSelfie = false;
            await _table.ReloadServerData();
            ShowSuccess("common.saved");
        }
        finally { _addBusy = false; }
    });
}
