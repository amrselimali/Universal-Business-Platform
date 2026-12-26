using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PosRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class PosRepository
{
    private static async Task<List<PaymentAccount>> ValidatePaymentsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, PosCheckoutInput input, decimal total,
        CancellationToken ct)
    {
        var result = new List<PaymentAccount>();

        foreach (var payment in input.Payments)
        {
            if (payment.Amount <= 0)
                throw new ValidationAppException("validation.voucher_amount");

            // الخزائن هي طرق الدفع: تُستنتج طريقة الخزينة الافتراضية وعمولة مزود الخدمة — 0093.
            var methodId = payment.TreasuryMethodId == Guid.Empty
                ? (Guid?)null
                : payment.TreasuryMethodId;
            var account = await connection.QuerySingleOrDefaultAsync<PaymentAccount>(
                new CommandDefinition("""
                SELECT t.id AS TreasuryId, m.id AS TreasuryMethodId, t.branch_id AS BranchId,
                       t.is_company_wide AS IsCompanyWide,
                       EXISTS (SELECT 1 FROM treasury_branches tb
                               WHERE tb.treasury_id = t.id
                                 AND tb.branch_id = @branchId) AS Linked,
                       t.treasury_type AS TreasuryType, t.account_id AS AccountId,
                       m.clearing_account_id AS ClearingAccountId,
                       t.collection_fee_account_id AS FeeAccountId,
                       t.collection_fee_percent AS FeePercent, 0::numeric AS FeeFixed,
                       t.provider_fee_account_id AS ProviderFeeAccountId,
                       t.provider_fee_percent AS ProviderFeePercent,
                       t.provider_fee_amount AS ProviderFeeFixed,
                       COALESCE(m.requires_reference, false) AS RequiresReference
                FROM treasuries t
                LEFT JOIN LATERAL (
                    SELECT mm.id, mm.clearing_account_id, mm.requires_reference
                    FROM treasury_methods mm
                    WHERE mm.treasury_id = t.id AND mm.is_active
                      AND (@methodId::uuid IS NULL OR mm.id = @methodId::uuid)
                    ORDER BY (mm.code = 'DEFAULT') DESC, mm.code
                    LIMIT 1
                ) m ON true
                WHERE t.id = @treasuryId AND t.is_active
                """, new { methodId, treasuryId = payment.TreasuryId, branchId = input.BranchId },
                tx, cancellationToken: ct));
            if (account is null || account.AccountId == Guid.Empty ||
                account.TreasuryMethodId == Guid.Empty)
                throw new ValidationAppException("validation.treasury_method_not_found");
            if (!account.IsCompanyWide && account.BranchId != input.BranchId && !account.Linked)
                throw new ValidationAppException("validation.treasury_branch_mismatch");
            if (account.RequiresReference && string.IsNullOrWhiteSpace(payment.Reference))
                throw new ValidationAppException("validation.reference_required");

            account.Amount = payment.Amount;
            account.Reference = payment.Reference;
            // تُحسب عمولة العميل وعمولة المزود من إجمالي المبلغ المسدد.
            account.Fee = account.FeePercent <= 0 ? 0m : Math.Round(
                payment.Amount * account.FeePercent / (100m + account.FeePercent), 2,
                MidpointRounding.AwayFromZero);
            var serviceBase = payment.Amount;
            account.ProviderFee = Math.Round(serviceBase * account.ProviderFeePercent / 100m +
                account.ProviderFeeFixed, 2, MidpointRounding.AwayFromZero);
            if (account.Fee < 0 || account.Fee >= payment.Amount)
                throw new ValidationAppException("validation.invalid_fee");
            if (account.ProviderFee < 0 || account.ProviderFee >= payment.Amount)
                throw new ValidationAppException("validation.invalid_fee");
            payment.TreasuryMethodId = account.TreasuryMethodId;
            result.Add(account);
        }

        var collected = Math.Round(result.Sum(p => p.Amount - p.Fee), 2,
            MidpointRounding.AwayFromZero);
        var advance = Math.Round(input.UnallocatedAdvanceAmount, 2,
            MidpointRounding.AwayFromZero);
        var use = Math.Round(input.UnallocatedAdvanceUseAmount, 2,
            MidpointRounding.AwayFromZero);
        if (advance < 0 || advance > collected || use < 0)
            throw new ValidationAppException("validation.unallocated_advance_amount");
        if (collected - advance + use > total)
            throw new ValidationAppException("validation.pos_payment_exceeds_total");

        return result;
    }
}
