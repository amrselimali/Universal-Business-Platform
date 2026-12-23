using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// إعادة احتساب عمولة التحصيل عند تعديل بيانات الشفت فقط، بنفس معادلتي الإنشاء:
/// عمولة العميل داخل المبلغ، وعمولة مزود الخدمة نسبة + ثابت لكل سطر دفع.
/// لا تغيير في المعادلات أو دورة العمل؛ الاختلاف أن التعديل لم يعد يترك
/// العمولتين على المبلغ/الخزينة القديمين.
/// </summary>
public sealed partial class ShiftEditRepository
{
    private sealed record VoucherFeeState(decimal Total, decimal Fee, decimal ProviderFee);

    private static async Task<VoucherFeeState?> RecalculateVoucherFeesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid voucherId, Guid treasuryId,
        VoucherFeeState old, bool moveToTreasuryMethod, CancellationToken ct)
    {
        var head = await connection.QuerySingleOrDefaultAsync<(string VoucherType,
            string ReceiptType, bool IsShiftSettlement, bool IsCustomerSettlement)>(
            new CommandDefinition("""
            SELECT v.voucher_type AS VoucherType, v.receipt_type AS ReceiptType,
                   v.is_shift_settlement AS IsShiftSettlement,
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           WHERE bs.voucher_id = v.id) AS IsCustomerSettlement
            FROM vouchers v WHERE v.id = @id
            """, new { id = voucherId }, tx, cancellationToken: ct));
        // عمولة التحصيل لسندات قبض التحصيل فقط؛ سند تسوية الشفت/حساب العميل
        // والإيصال العكسي ليست عمولتهم عمولة تحصيل فلا تُعاد كتابتها هنا.
        if (head.VoucherType != VoucherTypes.Receipt || head.IsShiftSettlement ||
            head.IsCustomerSettlement ||
            head.ReceiptType == VoucherReceiptTypes.Reversal)
            return null;

        var treasury = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid AccountId,
            decimal FeePercent, decimal ProviderFeePercent, decimal ProviderFeeFixed,
            Guid? MethodId)>(new CommandDefinition("""
            SELECT t.id AS Id, t.account_id AS AccountId,
                   t.collection_fee_percent AS FeePercent,
                   t.provider_fee_percent AS ProviderFeePercent,
                   t.provider_fee_amount AS ProviderFeeFixed,
                   (SELECT m.id FROM treasury_methods m
                    WHERE m.treasury_id = t.id AND m.is_active
                    ORDER BY (m.code = 'DEFAULT') DESC, m.code LIMIT 1) AS MethodId
            FROM treasuries t WHERE t.id = @id AND t.is_active
            """, new { id = treasuryId }, tx, cancellationToken: ct));
        if (treasury.Id == Guid.Empty || treasury.AccountId == Guid.Empty ||
            (moveToTreasuryMethod && treasury.MethodId is null))
            throw new ValidationAppException("validation.treasury_method_not_found");

        var lines = (await connection.QueryAsync<(Guid Id, decimal Amount)>(
            new CommandDefinition("""
            SELECT id AS Id, amount AS Amount FROM voucher_lines
            WHERE voucher_id = @id ORDER BY line_no, id FOR UPDATE
            """, new { id = voucherId }, tx, cancellationToken: ct))).ToList();

        decimal total = 0, feeTotal = 0, providerTotal = 0;
        foreach (var line in lines)
        {
            if (line.Amount <= 0)
                throw new ValidationAppException("validation.voucher_amount");
            var fee = treasury.FeePercent <= 0 ? 0m : Math.Round(
                line.Amount * treasury.FeePercent / (100m + treasury.FeePercent), 2,
                MidpointRounding.AwayFromZero);
            var providerFee = Math.Round(
                line.Amount * treasury.ProviderFeePercent / 100m + treasury.ProviderFeeFixed,
                2, MidpointRounding.AwayFromZero);
            if (fee < 0 || fee >= line.Amount || providerFee < 0 ||
                providerFee >= line.Amount)
                throw new ValidationAppException("validation.invalid_fee");
            total += line.Amount;
            feeTotal += fee;
            providerTotal += providerFee;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE voucher_lines
                SET fee_amount = @fee,
                    treasury_method_id = CASE WHEN @move THEN @methodId
                                              ELSE treasury_method_id END
                WHERE id = @id
                """, new { fee, move = moveToTreasuryMethod, methodId = treasury.MethodId,
                    id = line.Id }, tx, cancellationToken: ct));
        }

        var current = new VoucherFeeState(
            Math.Round(total, 2, MidpointRounding.AwayFromZero),
            Math.Round(feeTotal, 2, MidpointRounding.AwayFromZero),
            Math.Round(providerTotal, 2, MidpointRounding.AwayFromZero));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET total_amount = @total, fee_total = @fee,
                                provider_fee_total = @providerFee
            WHERE id = @id
            """, new { total = current.Total, fee = current.Fee,
                providerFee = current.ProviderFee, id = voucherId }, tx,
            cancellationToken: ct));

        await RescaleBookingPaymentsAsync(connection, tx, voucherId, old, current, ct);
        return current;
    }

    /// <summary>
    /// حساب العميلة: المسدد من الحجز هو صافي التحصيل (المبلغ − عمولة العميلة)،
    /// فتتحرك تخصيصات السند بنفس نسبة تغيّر الصافي حتى لا يبقى المستحق على
    /// عمولة قديمة. التخصيص الجزئي يبقى جزئيًا بنفس النسبة.
    /// </summary>
    private static async Task RescaleBookingPaymentsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid voucherId, VoucherFeeState old, VoucherFeeState current,
        CancellationToken ct)
    {
        var oldNet = old.Total - old.Fee;
        var newNet = current.Total - current.Fee;
        if (oldNet <= 0 || oldNet == newNet) return;

        var rows = (await connection.QueryAsync<(Guid Id, decimal Amount)>(
            new CommandDefinition("""
            SELECT id AS Id, amount AS Amount FROM booking_payments
            WHERE voucher_id = @id ORDER BY paid_at, id FOR UPDATE
            """, new { id = voucherId }, tx, cancellationToken: ct))).ToList();
        if (rows.Count == 0) return;

        var oldAllocated = rows.Sum(r => r.Amount);
        var target = Math.Round(oldAllocated * newNet / oldNet, 2,
            MidpointRounding.AwayFromZero);
        var remaining = target;
        for (var i = 0; i < rows.Count; i++)
        {
            var amount = i == rows.Count - 1
                ? remaining
                : Math.Round(target * rows[i].Amount / Math.Max(oldAllocated, 1m), 2,
                    MidpointRounding.AwayFromZero);
            amount = Math.Clamp(amount, 0, remaining);
            remaining = Math.Max(remaining - amount, 0);
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE booking_payments SET amount = @amount WHERE id = @id",
                new { amount, id = rows[i].Id }, tx, cancellationToken: ct));
        }
    }

    /// <summary>
    /// فرق العمولتين إذا كان شفت السند معتمدًا أصلًا وقيودهما المجمّعة رُحّلت:
    /// عمولة العميلة مدين الخزينة/دائن حسابها، وعمولة المزود مدين حسابها/دائن
    /// الخزينة، وبالعكس عند النقص. قبل الاعتماد لا يُستخدم هذا، لأن الاعتماد
    /// نفسه سيرحّل العمولتين بالقيم الجديدة.
    /// </summary>
    private static async Task PostVoucherFeeDifferencesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, string docNo, Guid treasuryId,
        VoucherFeeState old, VoucherFeeState current, Guid voucherId, Guid userId,
        CancellationToken ct)
    {
        var accounts = await connection.QuerySingleOrDefaultAsync<(Guid AccountId,
            Guid? FeeAccountId, Guid? ProviderFeeAccountId)>(new CommandDefinition("""
            SELECT account_id AS AccountId, collection_fee_account_id AS FeeAccountId,
                   provider_fee_account_id AS ProviderFeeAccountId
            FROM treasuries WHERE id = @id
            """, new { id = treasuryId }, tx, cancellationToken: ct));

        var feeDelta = current.Fee - old.Fee;
        if (feeDelta != 0 && accounts.FeeAccountId is { } feeAccount)
        {
            var amt = Math.Abs(feeDelta);
            if (feeDelta > 0)
                await PostDifferenceAsync(connection, tx, branchId, docNo,
                    accounts.AccountId, null, null, feeAccount, null, null, amt, voucherId,
                    userId, ct);
            else
                await PostDifferenceAsync(connection, tx, branchId, docNo,
                    feeAccount, null, null, accounts.AccountId, null, null, amt, voucherId,
                    userId, ct);
        }

        var providerDelta = current.ProviderFee - old.ProviderFee;
        if (providerDelta != 0 && accounts.ProviderFeeAccountId is { } providerAccount)
        {
            var amt = Math.Abs(providerDelta);
            if (providerDelta > 0)
                await PostDifferenceAsync(connection, tx, branchId, docNo,
                    providerAccount, null, null, accounts.AccountId, null, null, amt,
                    voucherId, userId, ct);
            else
                await PostDifferenceAsync(connection, tx, branchId, docNo,
                    accounts.AccountId, null, null, providerAccount, null, null, amt,
                    voucherId, userId, ct);
        }
    }
}
