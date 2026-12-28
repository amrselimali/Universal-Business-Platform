using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>كود مكوّن ShiftEditDialog — مفصول عن الوسم (تقسيم سقف 300 سطر، لا تغيير سلوك).</summary>
public partial class ShiftEditDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public Guid ShiftId { get; set; }
    [Parameter] public Guid BranchId { get; set; }

    private sealed class Row
    {
        private readonly HashSet<string> _fields;
        public ShiftEditableLine L { get; }
        public bool Editing { get; set; }
        public decimal Qty { get; set; }
        public decimal Price { get; set; }
        public decimal Amount { get; set; }
        public string? Desc { get; set; }
        public Guid? Emp { get; set; }
        public Guid? Tre { get; set; }
        public Guid? Acc { get; set; }
        public decimal MeterUnits { get; set; }
        public Guid? MeterAssetId { get; set; }
        /// <summary>العميلة المختارة في خلية تغيير عميلة عملية التنفيذ المباشر.</summary>
        public Partner? Customer { get; set; }

        public Row(ShiftEditableLine l)
        {
            L = l;
            _fields = l.Fields.ToHashSet(StringComparer.OrdinalIgnoreCase);
            Reset();
        }

        public void Reset()
        {
            Qty = L.Quantity; Price = L.UnitPrice; Amount = L.Amount; Desc = L.Description;
            Emp = L.EmployeeId; Tre = L.TreasuryId; Acc = L.AccountId;
            MeterUnits = L.MeterUnits; MeterAssetId = L.MeteredAssetId;
            Customer = L.PartyId is { } partyId
                ? new Partner { Id = partyId, NameAr = L.PartyName ?? "" } : null;
        }

        public bool Can(string f) => _fields.Contains(f);
        /// <summary>هل للسطر حقول قابلة للتعديل؟ (تسوية الحساب تُحذف فقط).</summary>
        public bool CanEdit => _fields.Count > 0;
    }

    private sealed record Opt(Guid Id, string Name);

    private List<Row> _rows = new();
    private IReadOnlyList<Opt> _accounts = Array.Empty<Opt>();
    private IReadOnlyList<Opt> _treasuries = Array.Empty<Opt>();
    private IReadOnlyList<Opt> _employees = Array.Empty<Opt>();
    private IReadOnlyList<Opt> _meterAssets = Array.Empty<Opt>();
    private readonly Dictionary<Guid, string> _accountNames = new();
    private bool _busy;
    private ActorContext? _actor;

    private static string EntityLabel(string t) => t switch
    {
        "voucher" => "إيصال/سند", "operating_expense" => "مصروف", "commercial_document" => "مستند",
        "booking" => "حجز", "booking_execution" => "خدمة منفذة",
        "service_transfer" => "تحويل خدمات", "customer_settlement" => "تسوية حساب عميل",
        "employee_advance" => "سلفة موظف", "cash_handover" => "تسليم نقدية",
        "clearing_settlement" => "تسوية حساب وسيط",
        "employee_session" => "جلسة موظف",
        _ => t
    };

    private string? AccountName(Row r) =>
        r.L.AccountId is { } id && _accountNames.TryGetValue(id, out var n) ? n : null;

    private static string Num(decimal d) =>
        d.ToString(System.Globalization.CultureInfo.InvariantCulture);

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var actor = await UserContext.RequireAsync();
            _actor = actor;
            var accounts = await Lookup.PostableAccountsAsync(actor);
            _accounts = accounts.Select(a => new Opt(a.Id, $"{a.Code} — {a.NameAr}")).ToList();
            foreach (var a in accounts) _accountNames[a.Id] = $"{a.Code} — {a.NameAr}";
            _treasuries = (await Lookup.TreasuriesAsync(actor, BranchId))
                .Select(t => new Opt(t.Id, t.NameAr)).ToList();
            _employees = (await MasterData.EmployeeOptionsAsync(actor))
                .Select(e => new Opt(e.Id, e.NameAr)).ToList();
            _meterAssets = (await EmployeeSessions.MeterAssetsAsync(actor, BranchId))
                .Select(a => new Opt(a.Id, $"{a.Code} — {a.NameAr}")).ToList();
            await ReloadAsync(actor);
        }
        catch (AppException ex) { Snackbar.Add(ErrorText(ex), Severity.Error); }
    }

    /// <summary>نص عرض العميلة في خلية التغيير — نفس نص خلية عميل نقطة البيع.</summary>
    private static string CustomerLabel(Partner? customer)
    {
        if (customer is null) return "";
        var label = string.IsNullOrWhiteSpace(customer.Code)
            ? customer.NameAr : $"{customer.Code} — {customer.NameAr}";
        if (!string.IsNullOrWhiteSpace(customer.Phone)) label += $" — {customer.Phone}";
        return label;
    }

    /// <summary>بحث العميلة الصحيحة بنفس بحث نقطة البيع داخل فرع الشفت.</summary>
    private async Task<IEnumerable<Partner>> SearchCustomersAsync(string? search,
        CancellationToken ct)
    {
        if (_actor is null) return Array.Empty<Partner>();
        return await Lookup.PartnersAsync(_actor, PartnerKind.Customer, search, ct, BranchId);
    }

    private async Task ReloadAsync(ActorContext actor)
    {
        var lines = await ShiftEdit.ListAsync(actor, ShiftId);
        _rows = lines.Select(l => new Row(l)).ToList();
    }

    private void StartEdit(Row row, bool reset = false)
    {
        row.Reset();
        row.Editing = !reset;
    }

    private async Task SaveRowAsync(Row row)
    {
        var changes = new List<(string Field, string? Value)>();
        // تغيير العميلة أولًا: ينقل العملية كلها، ثم تطبق باقي تعديلات السطر عليها.
        if (row.Can("customer") && row.Customer?.Id is { } customerId
            && customerId != row.L.PartyId)
            changes.Add(("customer", customerId.ToString()));
        if (row.Can("quantity") && row.Qty != row.L.Quantity)
            changes.Add(("quantity", Num(row.Qty)));
        if (row.Can("unit_price") && row.Price != row.L.UnitPrice)
            changes.Add(("unit_price", Num(row.Price)));
        if (row.Can("meter_asset") && row.MeterAssetId != row.L.MeteredAssetId)
            changes.Add(("meter_asset", row.MeterAssetId?.ToString()));
        if (row.Can("meter_units") && row.MeterUnits != row.L.MeterUnits)
            changes.Add(("meter_units", Num(row.MeterUnits)));
        if (row.Can("amount") && row.Amount != row.L.Amount)
            changes.Add(("amount", Num(row.Amount)));
        if (row.Can("description") && (row.Desc ?? "") != (row.L.Description ?? ""))
            changes.Add(("description", row.Desc));
        if (row.Can("employee") && row.Emp != row.L.EmployeeId)
            changes.Add(("employee", row.Emp?.ToString()));
        if (row.Can("treasury") && row.Tre != row.L.TreasuryId)
            changes.Add(("treasury", row.Tre?.ToString()));
        if (row.Can("account") && row.Acc != row.L.AccountId)
            changes.Add(("account", row.Acc?.ToString()));

        // حفظ سطر سند بلا تغيير الرقم يعيد احتساب عمولتي التحصيل على
        // الخادم، فيصلح سطرًا قديمًا في شفت مفتوح بمجرد فتحه وحفظه.
        if (changes.Count == 0 && row.L.EntityType == "voucher" && row.Can("amount"))
            changes.Add(("amount", Num(row.Amount)));
        if (changes.Count == 0) { row.Editing = false; return; }

        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            foreach (var (field, value) in changes)
            {
                await ShiftEdit.ApplyAsync(actor, new ShiftLineEditInput
                {
                    ShiftId = ShiftId, EntityType = row.L.EntityType, DocId = row.L.DocId,
                    LineId = row.L.LineId, Field = field, NewValue = value
                });
            }
            await ReloadAsync(actor);
            Snackbar.Add(T.T("common.saved"), Severity.Success);
        }
        catch (AppException ex) { Snackbar.Add(ErrorText(ex), Severity.Error); }
        finally { _busy = false; }
    }

    /// <summary>نص توضيحي لزر الحذف: يوضح سبب منع حذف السطر قبل الضغط.</summary>
    private string DeleteHint(Row row)
    {
        if (!row.L.CanDelete) return T.T("shift_edit.delete_blocked");
        if (row.L.EntityType == "booking_execution")
            return T.T("shift_edit.delete_execution_line");
        if (!string.IsNullOrWhiteSpace(row.L.ItemName) || !string.IsNullOrWhiteSpace(row.L.DocNo))
            return $"{T.T("shift_edit.delete")} — {row.L.ItemName ?? row.L.PartyName}";
        return T.T("shift_edit.delete");
    }

    /// <summary>
    /// حذف السطر نهائيًا من المصدر: يمنعه الخادم إذا كان على السطر تنفيذ أو حركة،
    /// ويُحذف السطر من كل الشاشات والتقارير لأن الحذف على المصدر لا على العرض.
    /// </summary>
    private async Task DeleteRowAsync(Row row, bool fullOperation = false)
    {
        if (_busy || !row.L.CanDelete) return;
        var isOperation = fullOperation;
        var isExecutionLine = row.L.EntityType == "booking_execution" && !fullOperation;
        var confirmed = await Dialogs.ShowMessageBoxAsync(
            T.T(isOperation ? "shift_edit.delete_operation"
                : isExecutionLine ? "shift_edit.delete_execution_line" : "shift_edit.delete"),
            $"{EntityLabel(row.L.EntityType)} {row.L.DocNo} — {row.L.ItemName ?? row.L.PartyName}: " +
            T.T(isOperation ? "shift_edit.delete_operation_confirm"
                : isExecutionLine ? "shift_edit.delete_execution_line_confirm"
                            : "shift_edit.delete_confirm"),
            yesText: T.T(isOperation ? "shift_edit.delete_operation"
                : isExecutionLine ? "shift_edit.delete_execution_line" : "shift_edit.delete"),
            cancelText: T.T("common.cancel"));
        if (confirmed != true) return;

        _busy = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var result = await ShiftEdit.DeleteAsync(actor, new ShiftLineDeleteInput
            {
                ShiftId = ShiftId, EntityType = row.L.EntityType, DocId = row.L.DocId,
                LineId = row.L.LineId, KeepPayment = isExecutionLine
            });
            await ReloadAsync(actor);
            Snackbar.Add(T.T(result.DocumentDeleted
                ? "shift_edit.deleted_with_document"
                : "shift_edit.deleted"), Severity.Success);
        }
        catch (AppException ex) { Snackbar.Add(ErrorText(ex), Severity.Error); }
        catch (Exception) { Snackbar.Add(T.T("error.generic"), Severity.Error); }
        finally { _busy = false; }
    }

    /// <summary>نص رسالة الخطأ مع استبدال وسائطها ({links} …) بتفصيل الارتباطات.</summary>
    private string ErrorText(AppException ex)
    {
        var text = T.T(ex.Code);
        foreach (var arg in ex.Args)
            text = text.Replace("{" + arg.Key + "}", arg.Value);
        return text;
    }
}
