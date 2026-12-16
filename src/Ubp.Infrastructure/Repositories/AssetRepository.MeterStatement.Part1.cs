using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من AssetRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class AssetRepository
{
    /// <summary>حساب افتراضي من إعدادات الحسابات (posting_defaults) إن كان مربوطًا — 0309.</summary>
    private static async Task<Guid?> DefaultPostingAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults
            WHERE setting_key = @key AND account_id IS NOT NULL
            """, new { key }, tx, cancellationToken: ct));

    /// <summary>
    /// حساب تحميل «حساب من الشجرة» أو «صيانة الجهاز» (0309): المختار إن وُجد، وصيانة
    /// الجهاز بلا اختيار تُرحَّل افتراضيًا على الحساب المربوط بحساب إيرادات تسويات
    /// عدادات الأجهزة في إعدادات الحسابات (واحتياطيًا إيراد المبيعات كالجانب الدائن).
    /// </summary>
    private static async Task<Guid> AccountOrMaintenanceChargeAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, AssetMeterAdjustmentInput input,
        CancellationToken ct)
    {
        var chargeAccount = input.AccountId;
        if (chargeAccount is null
            && input.ChargeType == MeterAdjustmentChargeTypes.Maintenance)
            chargeAccount = await DefaultPostingAccountAsync(connection, tx,
                                PostingKeys.MeterAdjustmentRevenue, ct)
                            ?? await DefaultPostingAccountAsync(connection, tx,
                                PostingKeys.SalesRevenue, ct)
                            ?? throw new ValidationAppException(
                                "validation.posting_account_missing",
                                new Dictionary<string, string>
                                {
                                    ["key"] = PostingKeys.MeterAdjustmentRevenue,
                                    ["module"] = "assets"
                                });
        if (chargeAccount is null)
            throw new ValidationAppException("validation.required_fields");
        var postable = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM accounts WHERE id = @id AND is_active AND NOT is_group)",
            new { id = chargeAccount }, tx, cancellationToken: ct));
        if (!postable)
            throw new ValidationAppException("validation.expense_account_not_postable");
        return chargeAccount.Value;
    }

    /// <summary>قيد تسوية العدّاد: مدين حساب التحميل / دائن الإيرادات (والعكس للوحدات السالبة).</summary>
    private static async Task<Guid> PostMeterAdjustmentEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? branchId, string assetCode, AssetMeterAdjustmentInput input,
        Guid adjustmentId, Guid chargeAccount, decimal total, Guid userId, CancellationToken ct)
    {
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var revenue = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults
            WHERE setting_key = @key AND account_id IS NOT NULL
            """, new { key = PostingKeys.MeterAdjustmentRevenue }, tx, cancellationToken: ct))
            ?? await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT account_id FROM posting_defaults
                WHERE setting_key = @key AND account_id IS NOT NULL
                """, new { key = PostingKeys.SalesRevenue }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.MeterAdjustmentRevenue, ["module"] = "assets" });

        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries (id, journal_id, branch_id, entry_date, reference,
                description, status, source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId::uuid, @date, @reference, @description, 'draft',
                    'meter_adjustment', @sourceId, @total, @total, @userId)
            """, new
        {
            entryId, journalId, branchId, date = input.AdjustedAt.Date,
            reference = "MTR-" + assetCode,
            description = $"تسوية عدّاد {assetCode}" +
                          (string.IsNullOrWhiteSpace(input.Note) ? "" : $" — {input.Note}"),
            sourceId = adjustmentId, total, userId
        }, tx, cancellationToken: ct));

        // اتجاه القيد ثابت مهما كانت إشارة التسوية (0231): مدين **حساب التحميل** (الافتراضي
        // employee_penalties عند التحميل على موظف، أو الحساب المختار) / دائن **إيرادات تسويات العدادات** — بالمبلغ المطلق.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                debit, credit, supplier_id, cost_center_id, branch_id, entry_date)
            VALUES (@line1, @entryId, 1, @chargeAccount, @desc, @amount, 0, NULL, NULL,
                    @branchId::uuid, @date),
                   (@line2, @entryId, 2, @revenueAccount, @desc, 0, @amount, NULL, NULL,
                    @branchId::uuid, @date)
            """, new
        {
            line1 = Guid.CreateVersion7(), line2 = Guid.CreateVersion7(), entryId,
            chargeAccount, revenueAccount = revenue, amount = total, branchId,
            date = input.AdjustedAt.Date, desc = $"تسوية عدّاد {assetCode}"
        }, tx, cancellationToken: ct));

        // لا يُرحَّل هنا: الترحيل يقرره استدعاء بوابة الشفت (مسودة على الشفت أو ترحيل فوري) — 0230.
        return entryId;
    }
}
