using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Partners;

public partial class PartnerDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public PartnerKind Kind { get; set; } = PartnerKind.Customer;
    [Parameter] public Partner? Model { get; set; }
    /// <summary>قيم مبدئية عند التكويد من شاشة أخرى (عملاء فيس بوك) — الحفظ بنفس الاشتراطات.</summary>
    [Parameter] public PartnerInput? Prefill { get; set; }
    [Inject] private PartnerService Partners { get; set; } = default!;
    [Inject] private BranchService Branches { get; set; } = default!;
    [Inject] private LookupService Lookup { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private CustomFieldService CustomFields { get; set; } = default!;
    [Inject] private SettingsService Settings { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    private MudForm _form = default!;
    private ElementReference _balancesSection;
    private PartnerInput _input = new();
    private IReadOnlyList<PartnerCategory> _categories = Array.Empty<PartnerCategory>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private IReadOnlyList<CustomFieldDefinition> _fields = Array.Empty<CustomFieldDefinition>();
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BalanceRow> _balances = new();
    private bool _busy;
    private IReadOnlyCollection<Guid> _branchIds = Array.Empty<Guid>();
    private bool _canUseCompanyScope;
    private bool _canAddOpeningBalances;
    private bool _noOpeningBalance;
    private string? _nextCode;
    private string _hiddenFields = "";
    private bool IsEdit => Model is not null;

    /// <summary>صف رصيد افتتاحي لخدمة داخل شاشة إضافة العميل — 0104.</summary>
    private sealed class BalanceRow
    {
        public ItemOption? Service { get; set; }
        public decimal Quantity { get; set; } = 1;
        public decimal UnitPrice { get; set; }
        private decimal _dueAmount;
        private bool _dueTouched;
        /// <summary>المبلغ المستحق على العميل يُدخل مباشرة؛ قبل لمسه يساوي الإجمالي كله.</summary>
        public decimal DueAmount
        {
            get => _dueTouched ? _dueAmount : Total;
            set { _dueAmount = value; _dueTouched = true; }
        }
        public decimal Total => Math.Round(Quantity * UnitPrice, 2, MidpointRounding.AwayFromZero);
        /// <summary>المسدد الداخلي المشتق من المستحق، لا يظهر في الشاشة.</summary>
        public decimal Paid => PartnerOpeningBalanceRules.PaidFromDue(Quantity, UnitPrice, DueAmount);
        /// <summary>المنفذ غير المسدد المخفي المشتق من تجاوز المستحق، لا يظهر في الشاشة.</summary>
        public decimal ExecutedDue =>
            PartnerOpeningBalanceRules.ExecutedDueFromDue(Quantity, UnitPrice, DueAmount);
    }

    /// <summary>كود العميل يُولَّد آليًا لكل فرع (بداية من 1) ولا يُعدَّل.</summary>
    private string CodeDisplay => IsEdit ? Model!.Code : _nextCode ?? "";

    protected override async Task OnInitializedAsync()
    {
        var actor = await UserContext.RequireAsync();
        _categories = await Partners.ListCategoriesAsync(actor, Kind, false);
        _branches = await Branches.OptionsAsync(actor);
        var entity = Kind == PartnerKind.Customer ? "customers" : "suppliers";
        _fields = (await CustomFields.ListActiveAsync(entity)).ToList();
        _hiddenFields = (await Settings.GetAsync()).CustomerDialogHiddenFields;

        // نطاق «الشركة» متاح فقط لمن يملك كل الفروع؛ غيره يُقيَّد بفرع من فروعه.
        _canUseCompanyScope = actor.IsSuperAdmin;
        // صلاحية مستقلة: قسم الأرصدة الافتتاحية يظهر فقط لمن يملكها — 0104.
        _canAddOpeningBalances = Kind == PartnerKind.Customer && !IsEdit &&
            await Permissions.HasAsync(actor, ScreenCodes.Customers,
                ActionCodes.AddOpeningBalances);

        if (Kind == PartnerKind.Customer && !IsEdit && !ShowField("opening_balances"))
            _noOpeningBalance = true;

        if (Model is null)
        {
            _input.ScopeType = "BRANCH";
            _input.BranchId = actor.CurrentBranchId ?? _branches.FirstOrDefault()?.Id
                              ?? actor.AllowedBranchIds.FirstOrDefault();
            if (Prefill is not null)
            {
                _input.NameAr = Prefill.NameAr;
                _input.Phone = Prefill.Phone;
                _input.WhatsAppPhone = Prefill.WhatsAppPhone;
                _input.Notes = Prefill.Notes;
                if (Prefill.BranchId is { } prefillBranch &&
                    _branches.Any(b => b.Id == prefillBranch))
                    _input.BranchId = prefillBranch;
            }
            _branchIds = _input.BranchId is { } firstBranch
                ? new[] { firstBranch } : Array.Empty<Guid>();
            await RefreshNextCodeAsync(actor);
            return;
        }

        _input = new PartnerInput
        {
            Code = Model.Code, NameAr = Model.NameAr, NameEn = Model.NameEn,
            CategoryId = Model.CategoryId, ScopeType = Model.ScopeType, BranchId = Model.BranchId,
            BranchIds = Model.BranchIds.ToList(),
            Phone = Model.Phone, Phone2 = Model.Phone2, WhatsAppPhone = Model.WhatsAppPhone,
            Email = Model.Email, Address = Model.Address,
            TaxNumber = Model.TaxNumber, CreditLimit = Model.CreditLimit, Notes = Model.Notes,
            IsActive = Model.IsActive, IsExternalDoctor = Model.IsExternalDoctor
        };
        _branchIds = Model.BranchIds.Length > 0 ? Model.BranchIds.ToList()
            : Model.BranchId is { } modelBranch ? new[] { modelBranch } : Array.Empty<Guid>();
        foreach (var pair in Model.CustomFields)
            _values[pair.Key] = pair.Value?.ToString();
    }

    /// <summary>يُحدِّث معاينة الكود التالي للفرع المختار (قراءة فقط).</summary>
    private async Task RefreshNextCodeAsync(ActorContext? actor = null)
    {
        if (Kind != PartnerKind.Customer || IsEdit) return;
        actor ??= await UserContext.RequireAsync();
        var scope = _input.ScopeType == "BRANCH" ? "BRANCH" : "COMPANY";
        _nextCode = await Partners.NextCodeAsync(actor, Kind,
            scope == "BRANCH" ? _input.BranchId : null, scope);
    }

    private async Task OnScopeChanged(string scopeType)
    {
        _input.ScopeType = scopeType == "COMPANY" && _canUseCompanyScope ? "COMPANY" : "BRANCH";
        if (_input.ScopeType == "BRANCH" && _input.BranchId is null)
            _input.BranchId = _branches.FirstOrDefault()?.Id;
        await RefreshNextCodeAsync();
    }

    private async Task OnBranchesChanged(IEnumerable<Guid> values)
    {
        _branchIds = values.ToList();
        _input.BranchIds = _branchIds.ToList();
        _input.BranchId = _branchIds.FirstOrDefault() is var first && first != Guid.Empty
            ? first : null;
        await RefreshNextCodeAsync();
    }

    private async Task OnBranchChanged(Guid? branchId)
    {
        _input.BranchId = branchId;
        await RefreshNextCodeAsync();
    }

    /// <summary>إظهار خلايا إضافة عميل من الإعدادات؛ التعديل والمورد كما هما.</summary>
    private bool ShowField(string key) =>
        Kind != PartnerKind.Customer || IsEdit ||
        CustomerDialogFieldRules.IsVisible(_hiddenFields, key);

    private bool ShowCustomField(CustomFieldDefinition field) =>
        Kind != PartnerKind.Customer || IsEdit ||
        CustomerDialogFieldRules.IsVisible(_hiddenFields,
            $"custom:{field.FieldKey}", field.IsRequired);

    private CustomFieldDefinition? PaperField => Kind == PartnerKind.Customer
        ? PartnerCustomFieldRules.FindPaperCode(_fields) : null;

    private IReadOnlyList<CustomFieldDefinition> VisibleCustomFields => _fields
        .Where(f => !ReferenceEquals(f, PaperField) && ShowCustomField(f)).ToList();

    private string BranchLabel(Guid branchId)
    {
        var branch = _branches.FirstOrDefault(b => b.Id == branchId);
        if (branch is null) return "";
        return T.Language == "en" && !string.IsNullOrWhiteSpace(branch.NameEn)
            ? branch.NameEn! : branch.NameAr;
    }

    private static string BranchSelectionText(IReadOnlyList<string> selectedNames) =>
        string.Join("، ", selectedNames);

    private string CategoryName(PartnerCategory category) =>
        T.Language == "en" && !string.IsNullOrWhiteSpace(category.NameEn) ? category.NameEn! : category.NameAr;

    private string Label(CustomFieldDefinition field) =>
        T.Language == "en" && !string.IsNullOrWhiteSpace(field.LabelEn) ? field.LabelEn! : field.LabelAr;

    private string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;
    private void Set(string key, string? value) => _values[key] = value;
    private bool GetBool(string key) => bool.TryParse(Get(key), out var value) && value;
    private void SetBool(string key, bool value) => _values[key] = value.ToString().ToLowerInvariant();

    private void Cancel() => MudDialog.Cancel();

    /// <summary>
    /// «لا يوجد رصيد افتتاحي» بديل صريح عند إضافة عميل بلا أرصدة. لا يُقبل تفعيله
    /// مع وجود صفوف أرصدة، ولا يُقبل الحفظ بلا أرصدة وبدون تفعيله.
    /// </summary>
    private void OnNoOpeningBalanceChanged(bool value)
    {
        if (value && _balances.Count > 0)
        {
            Snackbar.Add(T.T("validation.opening_balance_exclusive"), Severity.Warning);
            _noOpeningBalance = false;
            return;
        }
        _noOpeningBalance = value;
        StateHasChanged();
    }

    /// <summary>
    /// يُضيف صف رصيد افتتاحي ويُبقي قسم الأرصدة في مجال الرؤية. تأثير Ripple معطَّل على
    /// الزر لأن إدراج عنصر الموجة أثناء pointerdown كان يُغيّر تخطيط الحوار ويُعيد
    /// تمرير المحتوى لأعلى قبل إفلات الزر، فلا يصل حدث click — 0104.
    /// </summary>
    private async Task AddBalanceAsync()
    {
        if (_noOpeningBalance)
        {
            Snackbar.Add(T.T("validation.opening_balance_exclusive"), Severity.Warning);
            return;
        }
        _balances.Add(new BalanceRow());
        StateHasChanged();
        await Task.Yield();
        await FocusBalancesAsync();
    }

    private async Task RemoveBalance(BalanceRow row)
    {
        _balances.Remove(row);
        StateHasChanged();
        await Task.Yield();
        await FocusBalancesAsync();
    }

    /// <summary>يُمرِّر قسم الأرصدة إلى الرؤية بعد إضافة/حذف صف دون كسر حالة النموذج.</summary>
    private async Task FocusBalancesAsync()
    {
        try { await _balancesSection.FocusAsync(); }
        catch (JSException) { /* العنصر غير متاح أثناء إعادة الرسم — لا شيء يُفعل */ }
    }

    private async Task<IEnumerable<ItemOption>> SearchServices(string? search, CancellationToken ct)
    {
        var actor = await UserContext.RequireAsync();
        return await Lookup.ServiceItemsAsync(actor, search, 100, ct: ct);
    }

    private string ServiceLabel(ItemOption? service) => service is null ? "" :
        (T.Language == "en" && !string.IsNullOrWhiteSpace(service.NameEn)
            ? $"{service.Code} — {service.NameEn}"
            : $"{service.Code} — {service.NameAr}");

    private void OnServiceChanged(BalanceRow row, ItemOption? service)
    {
        row.Service = service;
        if (service is not null && row.UnitPrice == 0)
            row.UnitPrice = service.DefaultPrice;
        StateHasChanged();
    }

    /// <summary>التحقق من صفوف الأرصدة الافتتاحية قبل الحفظ (نفس قواعد الخادم) — 0104.</summary>
    private bool ValidateBalances()
    {
        for (var i = 0; i < _balances.Count; i++)
        {
            var row = _balances[i];
            var prefix = $"{T.T("partners.opening_balance_row")} {i + 1}";
            if (row.Service is null)
            {
                Snackbar.Add($"{prefix}: {T.T("validation.required_fields")}", Severity.Warning);
                return false;
            }
            var error = PartnerOpeningBalanceRules.ValidateDueLine(row.Quantity,
                row.UnitPrice, row.DueAmount);
            if (error is not null)
            {
                Snackbar.Add($"{prefix}: {T.T(error)}", Severity.Warning);
                return false;
            }
        }
        return true;
    }

    private async Task SaveAsync()
    {
        await _form.Validate();
        if (!_form.IsValid) return;
        var isNewCustomer = Kind == PartnerKind.Customer && !IsEdit;
        var hasBalances = isNewCustomer && _balances.Count > 0;
        if (isNewCustomer)
        {
            var openingError = PartnerOpeningBalanceRules.Validate(_noOpeningBalance,
                _balances.Count);
            if (openingError is not null)
            {
                Snackbar.Add(T.T(openingError), Severity.Warning);
                return;
            }
        }
        var withBalances = isNewCustomer && _canAddOpeningBalances && hasBalances;
        if (withBalances && !ValidateBalances()) return;
        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            _input.BranchIds = _branchIds.ToList();
            _input.CustomFields = _values.ToDictionary(p => p.Key, p => (object?)p.Value);
        _input.NoOpeningBalance = isNewCustomer ? _noOpeningBalance : null;
            _input.OpeningBalances = withBalances
                ? _balances.Select(r => new ServiceOpeningBalanceInput
                {
                    ServiceId = r.Service!.Id, Quantity = r.Quantity,
                    UnitPrice = r.UnitPrice, PaidAmount = r.Paid,
                    ExecutedDueAmount = r.ExecutedDue
                }).ToList()
                : new List<ServiceOpeningBalanceInput>();
            var saved = Model is null
                ? await Partners.CreateAsync(actor, Kind, _input)
                : await Partners.UpdateAsync(actor, Kind, Model.Id, Model.Version, _input);
            MudDialog.Close(DialogResult.Ok(saved));
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        finally { _busy = false; }
    }
}
