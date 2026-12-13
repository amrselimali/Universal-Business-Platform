using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class AccountingSettingsService
{
    /// <summary>ربط مفاتيح الترحيل بالحسابات؛ لا يُقبل إلا حساب قابل للترحيل ونشط.</summary>
    public async Task SetDefaultAsync(ActorContext actor, string settingKey, Guid? accountId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AccountingSettings, ActionCodes.Save, ct: ct);
        var types = await _settings.ListTypesAsync(ct);
        if (!types.Any(t => string.Equals(t.Key, settingKey, StringComparison.OrdinalIgnoreCase)))
            throw new ValidationAppException("validation.posting_key");

        if (accountId.HasValue)
        {
            var account = await _accounts.GetAsync(accountId.Value, ct)
                ?? throw new NotFoundAppException("validation.account_not_found");
            AssertAccountLinkable(settingKey, account);
        }

        // فخ الحساب المخزّن (0260 — أ): الحساب الحي لبنود الخصم المزروعة قبل الكتابة،
        // لتتبعها المزامنةُ بعده حيث كانت NULL أو تتبع الحي السابق.
        IReadOnlyList<PostingDefault>? defaultsBefore = null;
        if (IsSeededItemSyncKey(settingKey))
            defaultsBefore = await _settings.ListDefaultsAsync(ct);

        await _settings.SetDefaultAsync(settingKey, accountId, actor.UserId, ct);

        if (defaultsBefore is not null)
        {
            var defaultsAfter = await _settings.ListDefaultsAsync(ct);
            await _payrollItems.SyncSeededItemAccountsAsync(
                LiveDeductionAccount(defaultsBefore), LiveDeductionAccount(defaultsAfter),
                LiveSalaryExpenseAccount(defaultsBefore), LiveSalaryExpenseAccount(defaultsAfter),
                ct);
        }

        PostingReadinessService.InvalidateAll();
        await _audit.WriteAsync(actor, "posting_defaults", settingKey, "UPDATE", null,
            new { settingKey, accountId }, ct);
    }

    /// <summary>مفاتيح الترحيل التي تتبعها حسابات بنود المرتبات المزروعة (فخ 0260).</summary>
    private static bool IsSeededItemSyncKey(string settingKey) =>
        string.Equals(settingKey, PostingKeys.PayrollDeductionsPayable, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollPayable, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollSalaryExpense, StringComparison.OrdinalIgnoreCase);

    /// <summary>بوابة ربط حساب بمفتاح ترحيل — مشتركة بين الربط اليدوي
    /// (SetDefaultAsync) والربط الجماعي من تحميل الشجرة (LoadDefaultTreeAsync):
    /// مجموعة/غير نشط مرفوضان لكل المفاتيح؛ والحساب الطرفي مرفوض لمفاتيح
    /// المرتبات فقط — قيود المرتبات بلا طرف (لا تحمل عميلاً/مورّداً)، ومحفّز
    /// الترحيل يرفض سطور asset_receivable بلا customer_id وسطور
    /// liability_payable بلا supplier_id برسالة PARTY_REQUIRED — فالحساب الطرفي
    /// مرفوض عند الربط برمز واضح بدل الفشل الخام وقت الترحيل.
    /// (البديل الصحيح: asset_current / liability_current).</summary>
    private static void AssertAccountLinkable(string settingKey, Account account)
    {
        if (account.IsGroup || !account.IsActive)
            throw new ValidationAppException("validation.account_not_postable");
        if ((IsPayrollPostingKey(settingKey) || IsEmployeeSessionKey(settingKey))
            && account.AccountType is AccountTypes.AssetReceivable or AccountTypes.LiabilityPayable)
            throw new ValidationAppException("validation.offset_account_party_required");
    }

    /// <summary>مفتاحا جلسات الموظفين والتحميل العلاجي: قيودهما بلا طرف (لا عميل/مورّد)
    /// فلا يُربطان بحساب أطراف — 0280/0283.</summary>
    private static bool IsEmployeeSessionKey(string settingKey) =>
        string.Equals(settingKey, PostingKeys.EmployeeSessions, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.EmployeeTreatment, StringComparison.OrdinalIgnoreCase);

    /// <summary>مفاتيح ترحيل المرتبات: قيودها بلا طرف، فلا يُربط أي منها
    /// بحساب أطراف (asset_receivable / liability_payable) — انظر الرفض أعلاه.</summary>
    private static bool IsPayrollPostingKey(string settingKey) =>
        string.Equals(settingKey, PostingKeys.EmployeeAdvances, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.EmployeePenalties, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollSalaryExpense, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollLeaveExpense, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollGratuityExpense, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollPayable, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollTaxPayable, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollInsurancePayable, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollDeductionsPayable, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollEmployerExpense, StringComparison.OrdinalIgnoreCase)
        || string.Equals(settingKey, PostingKeys.PayrollEmployerPayable, StringComparison.OrdinalIgnoreCase);

    /// <summary>الحساب الحي لبنود الخصم المزروعة — نفس ترتيب COALESCE في 0239/0240/0253.</summary>
    private static Guid? LiveDeductionAccount(IReadOnlyList<PostingDefault> defaults)
    {
        Guid? Get(string key) => defaults.FirstOrDefault(d =>
            string.Equals(d.SettingKey, key, StringComparison.OrdinalIgnoreCase))?.AccountId;
        return Get(PostingKeys.PayrollDeductionsPayable) ?? Get(PostingKeys.PayrollPayable);
    }

    /// <summary>الحساب الحي لبند الإضافي المزروع OVERTIME — مصروف الراتب (0253).</summary>
    private static Guid? LiveSalaryExpenseAccount(IReadOnlyList<PostingDefault> defaults) =>
        defaults.FirstOrDefault(d =>
            string.Equals(d.SettingKey, PostingKeys.PayrollSalaryExpense,
                StringComparison.OrdinalIgnoreCase))?.AccountId;

    public async Task<IReadOnlyList<PostingDefaultType>> ListTypesAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AccountingSettings, ActionCodes.View, ct: ct);
        return await _settings.ListTypesAsync(ct);
    }

    public async Task<IReadOnlyList<PostingDefault>> ListDefaultsAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AccountingSettings, ActionCodes.View, ct: ct);
        return await _settings.ListDefaultsAsync(ct);
    }

    public async Task<IReadOnlyList<ItemCategoryAccount>> ListCategoryAccountsAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AccountingSettings, ActionCodes.View, ct: ct);
        return await _settings.ListCategoryAccountsAsync(ct);
    }

    public async Task SaveCategoryAccountAsync(ActorContext actor, ItemCategoryAccountInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AccountingSettings, ActionCodes.Save, ct: ct);
        if (input.InventoryAccountId == Guid.Empty || input.CogsAccountId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");

        foreach (var accountId in new[]
                 {
                     input.InventoryAccountId, input.CogsAccountId,
                     input.AdjustmentGainAccountId, input.AdjustmentLossAccountId
                 }.Where(id => id.HasValue))
        {
            var account = await _accounts.GetAsync(accountId!.Value, ct)
                ?? throw new NotFoundAppException("validation.account_not_found");
            if (account.IsGroup || !account.IsActive)
                throw new ValidationAppException("validation.account_not_postable");
        }

        try
        {
            await _settings.UpsertCategoryAccountAsync(Guid.CreateVersion7(), input, actor.UserId, ct);
            await _audit.WriteAsync(actor, "item_category_accounts", input.CategoryId.ToString(),
                "UPDATE", null, input, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    public async Task<MutationOutcome> RemoveCategoryAccountAsync(ActorContext actor, Guid categoryId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.AccountingSettings, ActionCodes.Save, ct: ct);
        if (!await _settings.DeleteCategoryAccountAsync(categoryId, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "item_category_accounts", categoryId.ToString(),
            "DELETE", null, null, ct);
        return new MutationOutcome(true, false, "common.deleted");
    }

    /// <summary>تحميل الشجرة القياسية ثم ملء حسابات الترحيل الافتراضية الناقصة فقط.</summary>
    public async Task<int> LoadDefaultTreeAsync(ActorContext actor, CancellationToken ct = default)
    {
        var created = await _accountService.SeedDefaultTreeAsync(actor, ct);

        var mapping = new Dictionary<string, string>
        {
            [PostingKeys.StockInventory] = "2150",
            [PostingKeys.StockCogs] = "5100",
            [PostingKeys.OpeningEquity] = "3100",
            [PostingKeys.StockAdjustmentGain] = "5410",
            [PostingKeys.StockAdjustmentLoss] = "5420",
            [PostingKeys.Rounding] = "5490",
            [PostingKeys.SalesRevenue] = "4100",
            [PostingKeys.CustomerReceivable] = "1110",
            [PostingKeys.VatOutput] = "2210",
            [PostingKeys.SupplierPayable] = "2100",
            [PostingKeys.VatInput] = "1140",
            [PostingKeys.PurchaseVariance] = "5430",
            [PostingKeys.RoundingDifference] = "5490",
            [PostingKeys.CustomerAdvances] = "1110",
            [PostingKeys.SupplierAdvances] = "2100",
            [PostingKeys.ExternalDoctor] = "1110",
            [PostingKeys.PaymentFees] = "5200",
            [PostingKeys.CashOverShort] = "5490",
            [PostingKeys.InterBranchClearing] = "1130",
            // حسابات المرتبات القياسية (غير طرفية — قيود المرتبات بلا عميل/مورّد):
            // بدونها يبقى فحص الاكتمال ناقصاً ويُرفض الترحيل/الجزاءات برسالة حساب مفقود.
            [PostingKeys.PayrollSalaryExpense] = "5210",
            [PostingKeys.PayrollLeaveExpense] = "5220",
            [PostingKeys.PayrollGratuityExpense] = "5230",
            [PostingKeys.PayrollEmployerExpense] = "5240",
            [PostingKeys.PayrollEmployerPayable] = "2290",
            [PostingKeys.PayrollPayable] = "2250",
            [PostingKeys.PayrollTaxPayable] = "2260",
            [PostingKeys.PayrollInsurancePayable] = "2270",
            [PostingKeys.PayrollDeductionsPayable] = "2280",
            [PostingKeys.EmployeeAdvances] = "1150",
            [PostingKeys.EmployeePenalties] = "1150",
            [PostingKeys.EmployeeSessions] = "1150",
            [PostingKeys.EmployeePenaltyRevenue] = "4910",
            [PostingKeys.MeterAdjustmentRevenue] = "4920"
        };

        var existing = (await _settings.ListDefaultsAsync(ct))
            .Where(d => d.AccountId.HasValue)
            .Select(d => d.SettingKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, code) in mapping)
        {
            if (existing.Contains(key)) continue;
            var account = await _accounts.GetByCodeAsync(code, ct);
            if (account is null)
            {
                // الحساب غير موجود أصلاً (الشجرة لم تنشئه): تخطٍّ مسجَّل بالسبب، لا ربط صامت.
                await _audit.WriteAsync(actor, "posting_defaults", key, "SKIP", null,
                    new { settingKey = key, code, reason = "validation.account_not_found" }, ct);
                continue;
            }
            try
            {
                // الربط يمر من نفس بوابة الربط اليدوي (SetDefaultAsync):
                // طرفي/مجموعة/غير نشط يُرفض هنا أيضاً، لا عبر المستودع مباشرة.
                AssertAccountLinkable(key, account);
            }
            catch (ValidationAppException ex)
            {
                // تخطٍّ مسجَّل بالسبب (يظهر في سجل التدقيق) ويستمر ربط باقي المفاتيح،
                // بدل إفشال تحميل الشجرة كله أو ربط حساب سيفشل أول ترحيل.
                await _audit.WriteAsync(actor, "posting_defaults", key, "SKIP", null,
                    new { settingKey = key, code, reason = ex.Code }, ct);
                continue;
            }
            await _settings.SetDefaultAsync(key, account.Id, actor.UserId, ct);
        }

        await _audit.WriteAsync(actor, "posting_defaults", "default-setup", "INSERT", null,
            new { created }, ct);
        return created;
    }
}
