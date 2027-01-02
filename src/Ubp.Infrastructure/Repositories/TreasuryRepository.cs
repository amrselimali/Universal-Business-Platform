using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository : IShiftGate
{
    Task<Guid> CreateTreasuryAsync(Guid id, TreasuryInput input, Guid userId, CancellationToken ct = default);
    Task<bool> UpdateTreasuryAsync(Guid id, TreasuryInput input, Guid userId,
        CancellationToken ct = default);
    Task<bool> SetTreasuryActiveAsync(Guid id, bool isActive, Guid userId,
        CancellationToken ct = default);
    /// <summary>متابعة الخزينة في الشفت (رصيدها = أول مدة عند فتح الشفت) — 0093.</summary>
    Task<bool> SetTreasuryFollowInShiftAsync(Guid id, bool followInShift,
        CancellationToken ct = default);
    /// <summary>عمولة التحصيل المحمَّلة من مزود الخدمة (نسبة + مبلغ ثابت + حساب) — 0093.</summary>
    Task<bool> SetProviderFeeAsync(Guid treasuryId, decimal percent, decimal amount,
        Guid? accountId, Guid userId, CancellationToken ct = default);
    Task<Guid> CreateMethodAsync(Guid id, TreasuryMethodInput input, Guid userId, CancellationToken ct = default);
    /// <summary>تعديل طريقة دفع مسجّلة (نفس خزينتها) — 0075.</summary>
    Task<bool> UpdateMethodAsync(Guid id, TreasuryMethodInput input, CancellationToken ct = default);
    /// <summary>تحديد متابعة طريقة الدفع في الشفت — 0075.</summary>
    Task<bool> SetMethodFollowInShiftAsync(Guid id, bool followInShift, CancellationToken ct = default);
    Task<IReadOnlyList<Treasury>> ListTreasuriesAsync(Guid? branchId, CancellationToken ct = default);
    /// <summary>خزائن الفرع مع إمكانية إظهار المؤرشفة — 0093.</summary>
    Task<IReadOnlyList<Treasury>> ListTreasuriesAsync(Guid? branchId, bool includeArchived,
        CancellationToken ct = default);
    /// <summary>يجعل الخزينة رئيسية ويلغي غيرها (خزينة رئيسية واحدة فقط).</summary>
    Task<bool> SetMainAsync(Guid treasuryId, Guid userId, CancellationToken ct = default);
    Task<Guid?> GetMainAsync(CancellationToken ct = default);
    Task<IReadOnlyList<TreasuryMethod>> ListMethodsAsync(Guid treasuryId, CancellationToken ct = default);
    /// <summary>كل طرق التحصيل المكوَّدة في خزائن الفرع (لقراءتها من شاشة POS).</summary>
    /// <summary>طريقة خزينة واحدة بمعرّفها (0314).</summary>
    Task<TreasuryMethod?> GetMethodAsync(Guid methodId, CancellationToken ct = default);
    Task<IReadOnlyList<TreasuryMethod>> ListBranchMethodsAsync(Guid branchId,
        CancellationToken ct = default);

    Task<Guid> CreateVoucherAsync(Guid id, VoucherInput input, Guid userId, CancellationToken ct = default);
    Task<Voucher?> GetVoucherAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<Voucher>> ListVouchersAsync(Guid? branchId, string? voucherType, string? status,
        int limit, CancellationToken ct = default);
    /// <summary>إيصالات عميل برقمه في الفروع المعروضة — حركات العميل.</summary>
    Task<IReadOnlyList<Voucher>> ListCustomerVouchersAsync(Guid customerId,
        IReadOnlyCollection<Guid> branchIds, int limit, CancellationToken ct = default);
    Task<Guid> PostVoucherAsync(Guid id, Guid userId, CancellationToken ct = default);
    /// <summary>ربط سند قبض مسودة بالشفت المفتوح (دفعة مقدمة دكتور خارجي) للترحيل مع الشفت.</summary>
    Task SetVoucherShiftAsync(Guid voucherId, Guid shiftId, CancellationToken ct = default);
    Task<bool> DeleteVoucherAsync(Guid id, CancellationToken ct = default);
    Task<bool> CancelVoucherAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<OpenDocument>> ListOpenDocumentsAsync(string partyType, Guid partyId,
        int limit, CancellationToken ct = default);
    Task<Guid> AllocateAsync(Guid voucherId, Guid documentId, decimal amount, Guid userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<VoucherAllocation>> ListAllocationsAsync(Guid voucherId,
        CancellationToken ct = default);

    Task<Guid> OpenShiftAsync(Guid id, ShiftInput input, Guid userId, CancellationToken ct = default);
    /// <summary>إغلاق شفت الفرع بعدّ نقدية لكل خزينة (مسودة)؛ counts = null إغلاق آلي.</summary>
    Task<Shift> CloseShiftAsync(Guid shiftId, IReadOnlyList<ShiftCashCountInput>? counts,
        ShiftSettlementInput? settlement, Guid userId, bool autoClosed,
        CancellationToken ct = default);
    /// <summary>معاينة تسوية شفت الدكتور الخارجي (إيرادات − تحصيلات).</summary>
    Task<ExternalDoctorSettlementPreview> GetExternalDoctorSettlementAsync(Guid shiftId,
        CancellationToken ct = default);
    /// <summary>معاينة إصلاح تخصيص تسويات الدكتور الخارجي القديمة — 0321.</summary>
    Task<IReadOnlyList<ExternalDoctorSettlementRepairRow>>
        PreviewExternalDoctorSettlementRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            CancellationToken ct = default);
    Task<ExternalDoctorSettlementRepairResult>
        ApplyExternalDoctorSettlementRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            IReadOnlyCollection<Guid> shiftIds, Guid userId,
            CancellationToken ct = default);
    /// <summary>معاينة إصلاح تخصيص إيصالات تحصيل تجاوزت صافي السند.</summary>
    Task<IReadOnlyList<ReceiptAllocationRepairRow>>
        PreviewReceiptAllocationRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            CancellationToken ct = default);
    Task<ReceiptAllocationRepairResult> ApplyReceiptAllocationRepairAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
        IReadOnlyCollection<Guid> voucherIds, Guid userId,
        CancellationToken ct = default);
    /// <summary>معاينة إصلاح تخصيص فرق تسويات شراء خدمة أخرى القديمة — 0323.</summary>
    Task<IReadOnlyList<SettlementDifferenceRepairRow>>
        PreviewSettlementDifferenceRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            CancellationToken ct = default);
    Task<SettlementDifferenceRepairResult>
        ApplySettlementDifferenceRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            IReadOnlyCollection<Guid> settlementIds, Guid userId,
            CancellationToken ct = default);
    /// <summary>عدّ النقدية المسجّل لكل خزينة في الشفت — 0076.</summary>
    Task<IReadOnlyList<ShiftCashCount>> ListCashCountsAsync(Guid shiftId,
        CancellationToken ct = default);
    /// <summary>تحديث القراءة الفعلية لعداد جهاز (تُرحَّل من الشفت) — 0078.</summary>
    Task<bool> SetMeterReadingAsync(Guid assetId, decimal value, Guid userId,
        CancellationToken ct = default);

    /// <summary>ترحيل الشفت للحسابات (تحويل حالتها إلى «تحت المراجعة») — 0079.</summary>
    Task<bool> PostShiftAsync(Guid shiftId, Guid userId, CancellationToken ct = default);

    /// <summary>نسبة عمولة التحصيل وحساب ترحيلها لكل خزينة — 0081.</summary>
    Task<bool> SetCollectionFeeAsync(Guid treasuryId, decimal percent, Guid? accountId,
        CancellationToken ct = default);

    /// <summary>تسليم نقدية من خزينة إلى حساب وسيط لنقدية الفرع — 0080.</summary>
    Task<Guid> CreateCashHandoverAsync(Guid id, CashHandoverInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>تحويل بين خزينتين مسودة مرتبط بالشفت المفتوح — 0363.</summary>
    Task<Guid> CreateTreasuryTransferAsync(Guid id, TreasuryTransferInput input,
        Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<CashHandover>> ListCashHandoversAsync(Guid branchId, DateTime? from,
        DateTime? to, int limit, CancellationToken ct = default);

    /// <summary>حفظ ملاحظات الشفت (0078).</summary>
    Task<bool> SaveShiftNotesAsync(Guid shiftId, string? notes, CancellationToken ct = default);
    /// <summary>حفظ النقد المعدود لخزينة داخل شفت مفتوح (مسودة) فور الكتابة — 0095.</summary>
    Task<bool> SaveCashCountAsync(Guid shiftId, Guid treasuryId, decimal countedCash,
        CancellationToken ct = default);
    /// <summary>حساب زيادة/عجز خاص بالخزينة يُستخدم عند اعتماد المحاسب — 0076.</summary>
    Task<bool> SetTreasuryOverShortAccountAsync(Guid treasuryId, Guid? accountId,
        CancellationToken ct = default);
    Task<Shift?> GetOpenShiftAsync(Guid branchId, CancellationToken ct = default);
    Task<Shift?> GetShiftAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<Shift>> ListShiftsAsync(Guid? branchId, DateTime? from, DateTime? to,
        int limit, CancellationToken ct = default);
    /// <summary>موظفو الفرع النشطون بلا موعد أو إجازة تغطي الفترة المحددة (لإغلاق الشفت).</summary>
    Task<IReadOnlyList<string>> ListEmployeesWithoutDayScheduleAsync(Guid branchId,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct = default);
    /// <summary>هل يشترط الفرع دوام اليوم التالي قبل إقفال الشفت اليدوي؟ (إعداد الفرع — 0329)</summary>
    Task<bool> BranchRequiresNextDayScheduleBeforeShiftCloseAsync(Guid branchId,
        CancellationToken ct = default);
    /// <summary>خيارا اشتراط دوام اليوم التالي للفرع: دائماً، وفي الشفت المسائي فقط — 0356.</summary>
    Task<(bool Always, bool EveningOnly)> BranchNextDayScheduleSettingsAsync(Guid branchId,
        CancellationToken ct = default);
    /// <summary>إدخالات النقد/العدادات الناقصة قبل إقفال الشفت اليدوي عند تفعيل إعداد الفرع — 0348.</summary>
    Task<IReadOnlyList<string>> ListMissingShiftCloseEntriesAsync(Guid shiftId,
        IReadOnlyList<ShiftCashCountInput>? counts, CancellationToken ct = default);

    /// <summary>أرصدة افتتاح الشفت للفرع: مرحل من الحسابات + تحت المراجعة + عدادات الأجهزة.</summary>
    Task<ShiftOpeningBalances> GetShiftOpeningBalancesAsync(Guid branchId,
        CancellationToken ct = default);
    Task<ShiftReport> GetShiftReportAsync(Guid shiftId, CancellationToken ct = default);
    /// <summary>حفظ لقطة الرصيد الحالي لشفت قديم مغلق بلا لقطة عند أول فتح لتقريره — 0318.</summary>
    Task EnsureLegacyShiftBalanceSnapshotAsync(Guid shiftId, Guid userId,
        CancellationToken ct = default);
    /// <summary>تثبيت تقرير شفت قديم مغلق بلا لقطة بشكله الحالي عند أول فتح — 0345.</summary>
    Task EnsureLegacyShiftReportSnapshotAsync(Guid shiftId, Guid userId,
        CancellationToken ct = default);
    /// <summary>رصيد عميل من تقرير شفت: حي للمفتوح ولقطة محفوظة للمغلق — 0318.</summary>
    Task<CustomerServiceBalance?> GetShiftCustomerBalanceAsync(Guid shiftId,
        Guid customerId, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<ShiftReviewItem>> ListReviewItemsAsync(Guid shiftId,
        CancellationToken ct = default);
    /// <summary>الحركات المسودة المعلّقة على الشفت والتي تُرحَّل عند اعتماد المراجعة — 0220.</summary>
    Task<IReadOnlyList<ShiftDraftPosting>> ListDraftPostingsAsync(Guid shiftId,
        CancellationToken ct = default);
    Task<Shift> ReviewShiftAsync(Guid shiftId, Guid userId, CancellationToken ct = default);
    /// <summary>الشفتات المفتوحة التي تجاوزت موعد الإغلاق الآلي (5 صباحاً).</summary>
    Task<IReadOnlyList<Shift>> ListShiftsDueForAutoCloseAsync(DateTimeOffset cutoff,
        CancellationToken ct = default);
    new Task<bool> HasOpenShiftAsync(Guid userId, Guid? branchId,
        IReadOnlyCollection<Guid> branchIds, CancellationToken ct = default);
    Task SaveDenominationsAsync(Guid shiftId, IReadOnlyList<ShiftDenominationInput> denominations,
        CancellationToken ct = default);
    Task<IReadOnlyList<ShiftDenomination>> ListDenominationsAsync(Guid shiftId,
        CancellationToken ct = default);
    Task<Shift> ReopenShiftAsync(Guid shiftId, string reason, Guid userId,
        CancellationToken ct = default);

    Task<IReadOnlyList<ClearingBalance>> ListClearingBalancesAsync(Guid? branchId,
        bool includeAllAccounts = false, CancellationToken ct = default);
    Task<Guid> SettleClearingAsync(Guid treasuryId, Guid clearingAccountId, decimal amount,
        DateTime docDate, string? reference, Guid userId, Guid? branchId = null,
        Guid? shiftId = null, CancellationToken ct = default);
}

public sealed partial class TreasuryRepository : ITreasuryRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;
    public TreasuryRepository(IDbConnectionFactory factory, SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<Guid> CreateMethodAsync(Guid id, TreasuryMethodInput input, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO treasury_methods (id, treasury_id, code, name_ar, name_en, method_type,
                clearing_account_id, fee_account_id, fee_percent, fee_fixed, requires_reference,
                follow_in_shift, created_by)
            VALUES (@id, @TreasuryId, @Code, @NameAr, @NameEn, @MethodType, @ClearingAccountId,
                    @FeeAccountId, @FeePercent, @FeeFixed, @RequiresReference, @FollowInShift,
                    @userId)
            RETURNING id
            """, new { id, input.TreasuryId, input.Code, input.NameAr, input.NameEn,
                input.MethodType, input.ClearingAccountId, input.FeeAccountId, input.FeePercent,
                input.FeeFixed, input.RequiresReference, input.FollowInShift, userId },
            cancellationToken: ct));
    }

    /// <summary>تعديل طريقة دفع مسجّلة: كل الحقول ما عدا الخزينة (تبقى كما هي) — 0075.</summary>
    public async Task<bool> UpdateMethodAsync(Guid id, TreasuryMethodInput input,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE treasury_methods SET code = @Code, name_ar = @NameAr, name_en = @NameEn,
                method_type = @MethodType, clearing_account_id = @ClearingAccountId,
                fee_account_id = @FeeAccountId, fee_percent = @FeePercent,
                fee_fixed = @FeeFixed, requires_reference = @RequiresReference,
                follow_in_shift = @FollowInShift
            WHERE id = @id AND treasury_id = @TreasuryId AND is_active
            """, new { id, input.TreasuryId, input.Code, input.NameAr, input.NameEn,
                input.MethodType, input.ClearingAccountId, input.FeeAccountId, input.FeePercent,
                input.FeeFixed, input.RequiresReference, input.FollowInShift },
            cancellationToken: ct)) > 0;
    }

    /// <summary>تشغيل/إيقاف متابعة طريقة الدفع في الشفت — 0075/0093.</summary>
    public async Task<bool> SetMethodFollowInShiftAsync(Guid id, bool followInShift,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var updated = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE treasury_methods SET follow_in_shift = @followInShift " +
            "WHERE id = @id AND is_active", new { id, followInShift }, tx,
            cancellationToken: ct)) > 0;
        if (!updated)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        // الخزينة هي طريقة الدفع: تُزامن علامة المتابعة على مستوى الخزينة — 0093.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE treasuries t SET follow_in_shift = EXISTS (
                SELECT 1 FROM treasury_methods m
                WHERE m.treasury_id = t.id AND m.is_active AND m.follow_in_shift)
            WHERE t.id = (SELECT treasury_id FROM treasury_methods WHERE id = @id)
            """, new { id }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>نسبة عمولة التحصيل وحساب ترحيلها — 0081.</summary>
    public async Task<bool> SetCollectionFeeAsync(Guid treasuryId, decimal percent,
        Guid? accountId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE treasuries SET collection_fee_percent = @percent,
                collection_fee_account_id = @accountId WHERE id = @treasuryId
            """, new { treasuryId, percent, accountId }, cancellationToken: ct)) > 0;
    }

    /// <summary>تحديد حساب زيادة/عجز الخزينة الذي يُرحّل عليه المحاسب — 0076.</summary>
    public async Task<bool> SetTreasuryOverShortAccountAsync(Guid treasuryId, Guid? accountId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE treasuries SET over_short_account_id = @accountId WHERE id = @treasuryId",
            new { treasuryId, accountId }, cancellationToken: ct)) > 0;
    }

    public async Task<IReadOnlyList<Treasury>> ListTreasuriesAsync(Guid? branchId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<Treasury>(new CommandDefinition("""
            SELECT t.id AS Id, t.branch_id AS BranchId,
                   t.is_company_wide AS IsCompanyWide,
                   t.code AS Code, t.name_ar AS NameAr,
                   t.name_en AS NameEn, t.treasury_type AS TreasuryType, t.account_id AS AccountId,
                   t.is_main AS IsMain,
                   a.code AS AccountCode, a.name_ar AS AccountName, t.opening_balance AS OpeningBalance,
                   t.over_short_account_id AS OverShortAccountId,
                   t.over_short_use_advances_account AS OverShortUseAdvancesAccount,
                   t.collection_fee_percent AS CollectionFeePercent,
                   t.collection_fee_account_id AS CollectionFeeAccountId,
                   t.provider_fee_percent AS ProviderFeePercent,
                   t.provider_fee_amount AS ProviderFeeAmount,
                   t.provider_fee_account_id AS ProviderFeeAccountId,
                   t.follow_in_shift AS FollowInShift,
                   t.payroll_only AS PayrollOnly,
                   t.shortage_charge_mode AS ShortageChargeMode,
                   t.shortage_other_account_id AS ShortageOtherAccountId,
                   t.is_active AS IsActive,
                   COALESCE((SELECT array_agg(tb.branch_id) FROM treasury_branches tb
                             WHERE tb.treasury_id = t.id), ARRAY[]::uuid[]) AS LinkedBranchIds
            FROM treasuries t JOIN accounts a ON a.id = t.account_id
            WHERE t.is_active AND (@branchId::uuid IS NULL OR t.is_company_wide
                                   OR t.branch_id = @branchId::uuid
                                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                                              WHERE tb.treasury_id = t.id
                                                AND tb.branch_id = @branchId::uuid))
            ORDER BY t.is_company_wide DESC, t.code
            """, new { branchId }, cancellationToken: ct))).ToList();
    }

    /// <summary>خزائن الفرع بما فيها المؤرشفة (شاشة الخزائن) — 0093.</summary>
    public async Task<IReadOnlyList<Treasury>> ListTreasuriesAsync(Guid? branchId,
        bool includeArchived, CancellationToken ct = default)
    {
        if (!includeArchived) return await ListTreasuriesAsync(branchId, ct);

        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<Treasury>(new CommandDefinition("""
            SELECT t.id AS Id, t.branch_id AS BranchId,
                   t.is_company_wide AS IsCompanyWide,
                   t.code AS Code, t.name_ar AS NameAr,
                   t.name_en AS NameEn, t.treasury_type AS TreasuryType, t.account_id AS AccountId,
                   t.is_main AS IsMain,
                   a.code AS AccountCode, a.name_ar AS AccountName, t.opening_balance AS OpeningBalance,
                   t.over_short_account_id AS OverShortAccountId,
                   t.over_short_use_advances_account AS OverShortUseAdvancesAccount,
                   t.collection_fee_percent AS CollectionFeePercent,
                   t.collection_fee_account_id AS CollectionFeeAccountId,
                   t.provider_fee_percent AS ProviderFeePercent,
                   t.provider_fee_amount AS ProviderFeeAmount,
                   t.provider_fee_account_id AS ProviderFeeAccountId,
                   t.follow_in_shift AS FollowInShift,
                   t.payroll_only AS PayrollOnly,
                   t.shortage_charge_mode AS ShortageChargeMode,
                   t.shortage_other_account_id AS ShortageOtherAccountId,
                   t.is_active AS IsActive,
                   COALESCE((SELECT array_agg(tb.branch_id) FROM treasury_branches tb
                             WHERE tb.treasury_id = t.id), ARRAY[]::uuid[]) AS LinkedBranchIds
            FROM treasuries t JOIN accounts a ON a.id = t.account_id
            WHERE @branchId::uuid IS NULL OR t.is_company_wide
                  OR t.branch_id = @branchId::uuid
                  OR EXISTS (SELECT 1 FROM treasury_branches tb
                             WHERE tb.treasury_id = t.id
                               AND tb.branch_id = @branchId::uuid)
            ORDER BY t.is_active DESC, t.is_company_wide DESC, t.code
            """, new { branchId }, cancellationToken: ct))).ToList();
    }

}
