using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من TreasuryRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class TreasuryRepository
{
    public async Task<IReadOnlyList<TreasuryMethod>> ListMethodsAsync(Guid treasuryId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<TreasuryMethod>(new CommandDefinition("""
            SELECT m.id AS Id, m.treasury_id AS TreasuryId, m.code AS Code, m.name_ar AS NameAr,
                   m.method_type AS MethodType, m.clearing_account_id AS ClearingAccountId,
                   m.fee_account_id AS FeeAccountId,
                   m.fee_percent AS FeePercent, m.fee_fixed AS FeeFixed,
                   m.requires_reference AS RequiresReference, m.is_active AS IsActive,
                   m.follow_in_shift AS FollowInShift, t.payroll_only AS PayrollOnly,
                   t.name_ar AS TreasuryName
            FROM treasury_methods m
            JOIN treasuries t ON t.id = m.treasury_id
            WHERE m.treasury_id = @treasuryId AND m.is_active
            ORDER BY m.code
            """, new { treasuryId }, cancellationToken: ct))).ToList();
    }

    /// <summary>طريقة خزينة واحدة بمعرّفها (0314) — للتحقق من الاختيار قبل حفظه.</summary>
    public async Task<TreasuryMethod?> GetMethodAsync(Guid methodId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<TreasuryMethod>(new CommandDefinition("""
            SELECT m.id AS Id, m.treasury_id AS TreasuryId, m.code AS Code, m.name_ar AS NameAr,
                   m.method_type AS MethodType, m.clearing_account_id AS ClearingAccountId,
                   m.fee_account_id AS FeeAccountId,
                   m.fee_percent AS FeePercent, m.fee_fixed AS FeeFixed,
                   m.requires_reference AS RequiresReference, m.is_active AS IsActive,
                   m.follow_in_shift AS FollowInShift, t.payroll_only AS PayrollOnly,
                   t.name_ar AS TreasuryName
            FROM treasury_methods m
            JOIN treasuries t ON t.id = m.treasury_id
            WHERE m.id = @methodId AND m.is_active AND t.is_active
            """, new { methodId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<TreasuryMethod>> ListBranchMethodsAsync(Guid branchId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<TreasuryMethod>(new CommandDefinition("""
            SELECT m.id AS Id, m.treasury_id AS TreasuryId, m.code AS Code, m.name_ar AS NameAr,
                   m.method_type AS MethodType, m.clearing_account_id AS ClearingAccountId,
                   m.fee_account_id AS FeeAccountId,
                   m.fee_percent AS FeePercent, m.fee_fixed AS FeeFixed,
                   m.requires_reference AS RequiresReference, m.is_active AS IsActive,
                   m.follow_in_shift AS FollowInShift, t.payroll_only AS PayrollOnly,
                   t.name_ar AS TreasuryName
            FROM treasury_methods m
            JOIN treasuries t ON t.id = m.treasury_id
            WHERE (t.is_company_wide OR t.branch_id = @branchId
                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                              WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
              AND t.is_active AND m.is_active
            ORDER BY t.code, m.code
            """, new { branchId }, cancellationToken: ct))).ToList();
    }
}
