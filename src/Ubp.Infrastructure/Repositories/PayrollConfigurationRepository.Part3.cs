using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollConfigurationRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollConfigurationRepository
{
    public async Task<Guid> CreateSourceSnapshotAsync(PayrollSourceSnapshot snapshot,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_source_snapshots
                (id, data_source_id, cutoff_at, period_from, period_to, source_reference)
            VALUES (@Id, @DataSourceId, @CutoffAt, @PeriodFrom, @PeriodTo, @SourceReference)
            RETURNING id
            """, new
        {
            Id = snapshot.Id == Guid.Empty ? Guid.NewGuid() : snapshot.Id, snapshot.DataSourceId,
            snapshot.CutoffAt, snapshot.PeriodFrom, snapshot.PeriodTo, snapshot.SourceReference
        }, cancellationToken: ct));
    }

    public async Task<int> CountSourceAllocationsAsync(Guid snapshotId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM payroll_source_allocations WHERE source_snapshot_id = @snapshotId
            """, new { snapshotId }, cancellationToken: ct));
    }

    public async Task CreateSourceAllocationsAsync(Guid snapshotId,
        IReadOnlyList<PayrollSourceAllocation> allocations, CancellationToken ct = default)
    {
        if (allocations.Count == 0) return;
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        foreach (var allocation in allocations)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_source_allocations
                    (id, source_snapshot_id, employee_id, allocation_method, source_value,
                     allocated_value, allocation_percent, rule_version)
                VALUES (@Id, @snapshotId, @EmployeeId, @AllocationMethod, @SourceValue,
                    @AllocatedValue, @AllocationPercent, @RuleVersion)
                """, new
            {
                Id = allocation.Id == Guid.Empty ? Guid.NewGuid() : allocation.Id, snapshotId,
                allocation.EmployeeId, allocation.AllocationMethod, allocation.SourceValue,
                allocation.AllocatedValue, allocation.AllocationPercent, allocation.RuleVersion
            }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PayrollSourceAllocation>> ListSourceAllocationsAsync(Guid? snapshotId = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollSourceAllocation>(new CommandDefinition("""
            SELECT id AS Id, source_snapshot_id AS SourceSnapshotId, employee_id AS EmployeeId,
                   allocation_method AS AllocationMethod, source_value AS SourceValue,
                   allocated_value AS AllocatedValue, allocation_percent AS AllocationPercent,
                   rule_version AS RuleVersion, created_at AS CreatedAt
            FROM payroll_source_allocations
            WHERE (@snapshotId IS NULL OR source_snapshot_id = @snapshotId)
              AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                    WHERE se.id = payroll_source_allocations.employee_id
                      AND se.is_senior_management))
            ORDER BY created_at DESC
            LIMIT 500
            """, new { snapshotId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }
}
