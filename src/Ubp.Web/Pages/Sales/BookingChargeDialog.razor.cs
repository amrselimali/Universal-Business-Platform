using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Sales;

/// <summary>
/// حوار «تحميل جلسة محجوزة على موظف / على حساب» (0283): يُفتح من حوار تحصيل
/// قيمة الخدمات المحجوزة بنقطة البيع وحده، لحجز واحد أو لعدة حجوزات بمبالغها
/// المدخلة هناك واختيار موظف/حساب واحد للجميع. السياق (السقف/المستحق/المسدد) وقائمة
/// التحميلات يُجلبان من الخادم بعد كل عملية، والسقف معروض فقط — الفرض خادمي.
/// خيار النوع يظهر بصلاحيته فقط، والمسودة وحدها قابلة للتعديل/الإلغاء وبصلاحية
/// نوعها (والتبديل بين النوعين يتطلب الصلاحيتين). الإغلاق يعيد Ok إن تغيّر شيء
/// لتحدّث الشاشة الأم قائمتها.
/// </summary>
public partial class BookingChargeDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter, EditorRequired] public Guid BranchId { get; set; }
    [Parameter, EditorRequired] public Guid BookingId { get; set; }
    [Parameter] public Guid? BookingLineId { get; set; }
    [Parameter] public string? BookingNo { get; set; }
    [Parameter] public string? CustomerName { get; set; }
    [Parameter] public string? ItemName { get; set; }
    /// <summary>النوع المختار مسبقًا من زر الشاشة الأم (employee/account).</summary>
    [Parameter] public string InitialKind { get; set; } = BookingChargeKinds.Employee;
    [Parameter] public bool CanChargeEmployee { get; set; }
    [Parameter] public bool CanChargeAccount { get; set; }
    /// <summary>وضع جماعي: حجوزات بمبالغها المدخلة في حوار التحصيل (فارغ = حجز واحد).</summary>
    [Parameter] public IReadOnlyList<BookingChargeBatchLine>? BatchLines { get; set; }

    [Inject] private BookingChargeService Charges { get; set; } = default!;
    [Inject] private MasterDataService MasterData { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private IDialogService Dialogs { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    private BookingChargeableInfo? _info;
    /// <summary>سقف كل حجز في وضع الدفعة من الخادم (لعرضه والتنبيه قبل الحفظ).</summary>
    private readonly Dictionary<Guid, BookingChargeableInfo> _batchInfos = new();
    private IReadOnlyList<BookingCharge> _charges = Array.Empty<BookingCharge>();
    private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
    private IReadOnlyList<Account> _accounts = Array.Empty<Account>();
    private string _kind = BookingChargeKinds.Employee;
    private Employee? _employee;
    private string _chargeType = EmployeeChargeTypes.EmployeeSessions;
    private Account? _account;
    private decimal _amount;
    private string? _notes;
    private BookingCharge? _editing;
    private bool _loading = true;
    private bool _busy;
    private bool _changed;

    /// <summary>السقف المعروض: عند تعديل مسودة يُضاف مبلغها (الخادم يستبعده من المسدد).</summary>
    private decimal DisplayCap =>
        (_info?.CapAmount ?? 0) + (_editing?.Amount ?? 0);

    private bool IsBatch => BatchLines is { Count: > 0 };
    /// <summary>مجموع قيم الدفعة كما عدّلها المستخدم في جدول حوار التحميل.</summary>
    private decimal BatchTotal => _batchRows.Sum(l => l.Amount);
    private decimal BatchCapTotal => _batchInfos.Values.Sum(i => i.CapAmount);
    /// <summary>أول سطر دفعة تتجاوز قيمته المعدلة سقف حجزه (تنبيه قبل الحفظ).</summary>
    private BatchRow? BatchOverCapLine => _batchRows.FirstOrDefault(l =>
        _batchInfos.TryGetValue(l.BookingId, out var info) && l.Amount > info.CapAmount);
    /// <summary>
    /// تحذير «لا مبلغ متاح»: في الدفعة فقط إن كان مجموعها صفرًا (السقف الفردي
    /// _info فارغ هناك فلا يُستخدم)، وفي الفردي عند سقف صفر حقيقي.
    /// </summary>
    private bool ShowNoCap => _editing is null
        && (IsBatch ? BatchTotal <= 0 : DisplayCap <= 0);

    private bool CannotSave => _busy || _loading
        || (_editing is null && IsBatch
            ? BatchTotal <= 0 || _batchRows.Any(l => l.Amount <= 0)
              || BatchOverCapLine is not null
            : _amount <= 0 || (_editing is null && DisplayCap <= 0))
        || (_kind == BookingChargeKinds.Employee ? _employee is null : _account is null);

    protected override async Task OnInitializedAsync()
    {
        InitBatchRows();
        _kind = InitialKind == BookingChargeKinds.Account && CanChargeAccount
            ? BookingChargeKinds.Account
            : CanChargeEmployee ? BookingChargeKinds.Employee : BookingChargeKinds.Account;
        try
        {
            var actor = await UserContext.RequireAsync();
            if (CanChargeEmployee)
                _employees = await MasterData.EmployeeBranchOptionsAsync(actor, BranchId);
            if (CanChargeAccount)
                _accounts = await Lookup.PostableAccountsAsync(actor);
            await ReloadAsync(actor);
            _amount = _info?.CapAmount ?? 0;
        }
        catch (AppException ex) { Snackbar.Add(ErrorText.Of(T, ex), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _loading = false; }
    }

    /// <summary>إعادة جلب السياق والقائمة من الخادم بعد كل عملية.</summary>
    private async Task ReloadAsync(ActorContext actor)
    {
        if (IsBatch)
        {
            _info = null;
            _batchInfos.Clear();
            var all = new List<BookingCharge>();
            foreach (var line in BatchLines!)
            {
                _batchInfos[line.BookingId] =
                    await Charges.GetChargeableAsync(actor, BranchId, line.BookingId);
                all.AddRange(await Charges.ListForBookingAsync(actor, BranchId,
                    line.BookingId));
            }
            _charges = all;
            return;
        }
        _info = await Charges.GetChargeableAsync(actor, BranchId, BookingId);
        _charges = await Charges.ListForBookingAsync(actor, BranchId, BookingId);
    }

    private void OnKindChanged(string kind)
    {
        _kind = kind;
        StateHasChanged();
    }

    private Task<IEnumerable<Employee>> SearchEmployees(string? search,
        CancellationToken ct) =>
        Task.FromResult(_employees.Where(e =>
            string.IsNullOrWhiteSpace(search)
            || e.Code.Contains(search, StringComparison.OrdinalIgnoreCase)
            || e.NameAr.Contains(search, StringComparison.OrdinalIgnoreCase)));

    private Task<IEnumerable<Account>> SearchAccounts(string? search,
        CancellationToken ct) =>
        Task.FromResult(_accounts.Where(a =>
            string.IsNullOrWhiteSpace(search)
            || a.Code.Contains(search, StringComparison.OrdinalIgnoreCase)
            || a.NameAr.Contains(search, StringComparison.OrdinalIgnoreCase)));

    private static string EmployeeLabel(Employee? employee) =>
        employee is null ? ""
        : string.IsNullOrEmpty(employee.Code) ? employee.NameAr
        : $"{employee.Code} — {employee.NameAr}";

    private static string AccountLabel(Account? account) =>
        account is null ? "" : $"{account.Code} — {account.NameAr}";

    /// <summary>هدف التحميل المعروض: الموظف (ونوع حسابه) أو الحساب المدين.</summary>
    private string ChargeTarget(BookingCharge charge) =>
        charge.ChargeKind == BookingChargeKinds.Account
            ? charge.DebitAccountName ?? "—"
            : $"{charge.EmployeeName ?? "—"} — {T.T($"booking_charge.type_{charge.EmployeeChargeType ?? EmployeeChargeTypes.EmployeeSessions}")}";

    private static Color StatusColor(BookingCharge charge) =>
        charge.Status == BookingChargeStatuses.Posted ? Color.Success : Color.Warning;

    /// <summary>التعديل/الإلغاء للمسودة فقط وبصلاحية نوع التحميل.</summary>
    private bool CanManage(BookingCharge charge) =>
        charge.Status == BookingChargeStatuses.Draft
        && (charge.ChargeKind == BookingChargeKinds.Account
            ? CanChargeAccount : CanChargeEmployee);

    /// <summary>تعبئة الحقول من تحميل مسودة؛ تبديل النوع متاح إن ملك الصلاحيتين.</summary>
    private void StartEdit(BookingCharge charge)
    {
        _editing = charge;
        _kind = charge.ChargeKind;
        _employee = _employees.FirstOrDefault(e => e.Id == charge.EmployeeId)
            // موظف التحميل القائم محجوب عن القائمة: يبقى مختاراً باسمه المقنّع (0326).
            ?? (charge.EmployeeId is { } hiddenId
                ? new Employee { Id = hiddenId, Code = "", NameAr = charge.EmployeeName ?? "" }
                : null);
        _chargeType = charge.EmployeeChargeType ?? EmployeeChargeTypes.EmployeeSessions;
        _account = _accounts.FirstOrDefault(a => a.Id == charge.DebitAccountId);
        _amount = charge.Amount;
        _notes = charge.Notes;
        StateHasChanged();
    }

    private void ResetForm()
    {
        _editing = null;
        _employee = null;
        _account = null;
        _chargeType = EmployeeChargeTypes.EmployeeSessions;
        _notes = null;
        _amount = _info?.CapAmount ?? 0;
        StateHasChanged();
    }

    private async Task SaveAsync()
    {
        if (_kind == BookingChargeKinds.Employee && _employee is null)
        {
            Snackbar.Add(T.T("booking_charge.select_employee"), Severity.Warning);
            return;
        }
        if (_kind == BookingChargeKinds.Account && _account is null)
        {
            Snackbar.Add(T.T("booking_charge.select_account"), Severity.Warning);
            return;
        }
        if (_editing is null && IsBatch)
        {
            await SaveBatchAsync();
            return;
        }
        if (_amount <= 0)
        {
            Snackbar.Add(T.T("validation.booking_charge_amount"), Severity.Warning);
            return;
        }
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var input = new BookingChargeInput
            {
                BranchId = BranchId,
                BookingId = BookingId,
                BookingLineId = _editing?.BookingLineId ?? BookingLineId,
                ChargeKind = _kind,
                EmployeeId = _kind == BookingChargeKinds.Employee ? _employee!.Id : null,
                EmployeeChargeType = _kind == BookingChargeKinds.Employee ? _chargeType : null,
                DebitAccountId = _kind == BookingChargeKinds.Account ? _account!.Id : null,
                Amount = _amount,
                DocDate = DateTime.Today,
                Notes = string.IsNullOrWhiteSpace(_notes) ? null : _notes.Trim()
            };
            if (_editing is null)
            {
                await Charges.CreateAsync(actor, input);
                Snackbar.Add(T.T("booking_charge.created"), Severity.Success);
            }
            else
            {
                await Charges.UpdateAsync(actor, _editing.Id, input);
                Snackbar.Add(T.T("booking_charge.updated"), Severity.Success);
            }
            _changed = true;
            await ReloadAsync(actor);
            ResetForm();
        }
        catch (AppException ex) { Snackbar.Add(ErrorText.Of(T, ex), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task CancelChargeAsync(BookingCharge charge)
    {
        var confirmed = await Dialogs.ShowMessageBoxAsync(
            T.T("booking_charge.cancel_charge"), T.T("booking_charge.cancel_confirm"),
            yesText: T.T("booking_charge.cancel_charge"), cancelText: T.T("common.cancel"));
        if (confirmed != true) return;
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            await Charges.CancelAsync(actor, charge.Id);
            Snackbar.Add(T.T("booking_charge.cancelled_done"), Severity.Success);
            _changed = true;
            if (_editing?.Id == charge.Id) _editing = null;
            await ReloadAsync(actor);
            ResetForm();
        }
        catch (AppException ex) { Snackbar.Add(ErrorText.Of(T, ex), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _busy = false; }
    }

    /// <summary>الإغلاق يعيد Ok إن حدث إنشاء/تعديل/إلغاء لتحدّث الشاشة الأم قائمتها.</summary>
    private void Close()
    {
        if (_changed) MudDialog.Close(DialogResult.Ok(true));
        else MudDialog.Cancel();
    }
}
