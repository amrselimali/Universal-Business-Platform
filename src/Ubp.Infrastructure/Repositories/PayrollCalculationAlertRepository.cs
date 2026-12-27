using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تنبيهات احتساب المرتبات النصية اليدوية (0364): إدارة من إعداد
/// المرتبات، وقراءة المفعّلة لفروع دورة في الزيادة التالية (تاب
/// «تنبيهاتي»). فرع فارغ = الشركة كلها.
/// </summary>
public interface IPayrollCalculationAlertRepository
{
    Task<IReadOnlyList<PayrollCalculationAlert>> ListAsync(
        CancellationToken ct = default);

    /// <summary>
    /// المفعّلة الظاهرة لدورة بفروعها: تنبيهات الشركة كلها دائماً،
    /// وتنبيه الفرع فقط لو فرعه ضمن فروع الدورة، بترتيب العرض.
    /// </summary>
    Task<IReadOnlyList<PayrollCalculationAlert>> ListEnabledForBranchesAsync(
        IReadOnlyCollection<Guid> branchIds, CancellationToken ct = default);

    /// <summary>
    /// المفعّلة الظاهرة لدورة بعينها — لتاب «تنبيهاتي»: فروع الدورة هي
    /// فرعها المحدد وفروع موظفيها المسجلين فيها، فتنبيه الشركة يظهر
    /// دائماً وتنبيه الفرع فقط لو فرعه ضمنها، بترتيب العرض.
    /// </summary>
    Task<IReadOnlyList<PayrollCalculationAlert>> ListEnabledForRunAsync(
        Guid runId, CancellationToken ct = default);

    Task<Guid> SaveAsync(PayrollCalculationAlert alert, Guid? userId,
        CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public sealed class PayrollCalculationAlertRepository
    : IPayrollCalculationAlertRepository
{
    private readonly IDbConnectionFactory _factory;
    public PayrollCalculationAlertRepository(IDbConnectionFactory factory) =>
        _factory = factory;

    private const string SelectSql = """
        SELECT a.id AS Id, a.message AS Message, a.branch_id AS BranchId,
               b.name_ar AS BranchNameAr, b.name_en AS BranchNameEn,
               a.is_enabled AS IsEnabled, a.sort_order AS SortOrder
        FROM payroll_calculation_alerts a
        LEFT JOIN branches b ON b.id = a.branch_id
        """;

    public async Task<IReadOnlyList<PayrollCalculationAlert>> ListAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCalculationAlert>(
            new CommandDefinition(
                SelectSql + " ORDER BY a.sort_order, a.created_at",
                cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCalculationAlert>>
        ListEnabledForBranchesAsync(IReadOnlyCollection<Guid> branchIds,
            CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCalculationAlert>(
            new CommandDefinition(
                SelectSql + """
                 WHERE a.is_enabled
                   AND (a.branch_id IS NULL OR a.branch_id = ANY(@branchIds))
                 ORDER BY a.sort_order, a.created_at
                """,
                new { branchIds = branchIds.ToArray() },
                cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<PayrollCalculationAlert>>
        ListEnabledForRunAsync(Guid runId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCalculationAlert>(
            new CommandDefinition(
                SelectSql + """
                 WHERE a.is_enabled
                   AND (a.branch_id IS NULL OR a.branch_id IN (
                       SELECT branch_id FROM payroll_runs
                        WHERE id = @runId AND branch_id IS NOT NULL
                       UNION
                       SELECT branch_id FROM payroll_run_employees
                        WHERE run_id = @runId AND branch_id IS NOT NULL))
                 ORDER BY a.sort_order, a.created_at
                """,
                new { runId },
                cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveAsync(PayrollCalculationAlert alert,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        if (alert.Id == Guid.Empty)
        {
            alert.Id = await connection.ExecuteScalarAsync<Guid>(
                new CommandDefinition("""
                INSERT INTO payroll_calculation_alerts
                    (message, branch_id, is_enabled, sort_order,
                     created_by, updated_by)
                VALUES (@Message, @BranchId, @IsEnabled, @SortOrder,
                        @userId, @userId)
                RETURNING id
                """, new
                {
                    alert.Message, alert.BranchId, alert.IsEnabled,
                    alert.SortOrder, userId
                }, cancellationToken: ct));
            return alert.Id;
        }

        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_calculation_alerts
            SET message = @Message, branch_id = @BranchId,
                is_enabled = @IsEnabled, sort_order = @SortOrder,
                updated_by = @userId, updated_at = now()
            WHERE id = @Id
            """, new
        {
            alert.Id, alert.Message, alert.BranchId, alert.IsEnabled,
            alert.SortOrder, userId
        }, cancellationToken: ct));
        if (rows == 0)
            throw new InvalidOperationException("payroll alert not found");
        return alert.Id;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_calculation_alerts WHERE id = @id",
            new { id }, cancellationToken: ct));
    }
}
