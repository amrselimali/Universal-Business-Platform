using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollConfigurationRepository — بنود الموظف وسياسات البنود (0270).</summary>
public sealed partial class PayrollConfigurationRepository
{
    private const string EmployeeItemsSelect = """
        SELECT ei.id AS Id, ei.employee_id AS EmployeeId, ei.payroll_item_id AS PayrollItemId,
            pi.code AS ItemCode, pi.name_ar AS ItemNameAr, ei.is_active AS IsActive,
            ei.amount AS Amount, ei.version AS Version,
            ei.created_by AS CreatedBy, ei.created_at AS CreatedAt,
            ei.updated_by AS UpdatedBy, ei.updated_at AS UpdatedAt
        FROM payroll_employee_items ei
        JOIN payroll_items pi ON pi.id = ei.payroll_item_id
        """;

    public async Task<IReadOnlyList<PayrollEmployeeItem>> ListEmployeeItemsAsync(Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollEmployeeItem>(new CommandDefinition(
            EmployeeItemsSelect + " WHERE ei.employee_id = @employeeId "
            + "ORDER BY pi.manual_sort_code ASC NULLS LAST, pi.name_ar, pi.code",
            new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollEmployeeItem>> EnsureEmployeeItemsAsync(Guid employeeId,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // صف لكل بند نشط غير نظامي لم يُنشأ له صف بعد — بلا تعديل لأي صف قائم.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_employee_items
                (id, employee_id, payroll_item_id, is_active, amount, created_by, updated_by)
            SELECT gen_random_uuid(), @employeeId, pi.id, false, 0, @userId, @userId
            FROM payroll_items pi
            WHERE pi.is_active
              AND pi.code NOT IN ('OVERTIME', 'ABSENCE_DEDUCTION', 'LOAN_DEDUCTION', 'PENALTY_DEDUCTION', 'EMPLOYEE_SESSION_DEDUCTION')
              AND NOT EXISTS (
                  SELECT 1 FROM payroll_employee_items ei
                  WHERE ei.employee_id = @employeeId AND ei.payroll_item_id = pi.id)
            """, new { employeeId, userId }, cancellationToken: ct));
        var rows = await connection.QueryAsync<PayrollEmployeeItem>(new CommandDefinition(
            EmployeeItemsSelect + " WHERE ei.employee_id = @employeeId "
            + "ORDER BY pi.manual_sort_code ASC NULLS LAST, pi.name_ar, pi.code",
            new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task SaveEmployeeItemsAsync(Guid employeeId, IReadOnlyList<PayrollEmployeeItem> rows,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // حارس: بنود النظام بلا خلية يدوية — تُرفض هنا لا من الشاشة فقط.
        var systemIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM payroll_items
            WHERE code IN ('OVERTIME', 'ABSENCE_DEDUCTION', 'LOAN_DEDUCTION', 'PENALTY_DEDUCTION', 'EMPLOYEE_SESSION_DEDUCTION')
            """, tx, cancellationToken: ct))).ToHashSet();
        foreach (var row in rows)
        {
            if (systemIds.Contains(row.PayrollItemId))
                throw new ValidationAppException("validation.payroll_policy_system_item",
                    new Dictionary<string, string>
                    {
                        ["item"] = string.IsNullOrWhiteSpace(row.ItemCode)
                            ? row.PayrollItemId.ToString() : row.ItemCode
                    });
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_employee_items
                    (id, employee_id, payroll_item_id, is_active, amount, created_by, updated_by)
                VALUES (COALESCE(NULLIF(@Id, '00000000-0000-0000-0000-000000000000'),
                                 gen_random_uuid()),
                        @employeeId, @PayrollItemId, @IsActive, @Amount, @userId, @userId)
                ON CONFLICT (employee_id, payroll_item_id) DO UPDATE
                    SET is_active = EXCLUDED.is_active, amount = EXCLUDED.amount,
                        updated_by = @userId, updated_at = now(),
                        version = payroll_employee_items.version + 1
                """, new
            {
                row.Id, employeeId, row.PayrollItemId, row.IsActive, row.Amount, userId
            }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<int> CopyEmployeeItemsAsync(Guid sourceEmployeeId, Guid targetEmployeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_employee_items
                (id, employee_id, payroll_item_id, is_active, amount)
            SELECT gen_random_uuid(), @targetEmployeeId, payroll_item_id, is_active, amount
            FROM payroll_employee_items WHERE employee_id = @sourceEmployeeId
            ON CONFLICT (employee_id, payroll_item_id) DO UPDATE
                SET is_active = EXCLUDED.is_active, amount = EXCLUDED.amount,
                    updated_at = now(), version = payroll_employee_items.version + 1
            """, new { sourceEmployeeId, targetEmployeeId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollItemPolicy>> ListItemPoliciesAsync(Guid? itemId = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollItemPolicy>(new CommandDefinition("""
            SELECT p.id AS Id, p.payroll_item_id AS PayrollItemId,
                pi.code AS ItemCode, pi.name_ar AS ItemNameAr, p.method AS Method,
                p.parameters::text AS Parameters, p.formula_code AS FormulaCode,
                p.effective_from AS EffectiveFrom, p.effective_to AS EffectiveTo,
                p.is_active AS IsActive,
                p.missing_day_as_absence AS MissingDayAsAbsence,
                p.only_time_managed AS OnlyTimeManaged,
                p.exclude_weekends AS ExcludeWeekends,
                p.exclude_approved_leaves AS ExcludeApprovedLeaves,
                p.version AS Version,
                p.created_by AS CreatedBy, p.created_at AS CreatedAt,
                p.updated_by AS UpdatedBy, p.updated_at AS UpdatedAt
            FROM payroll_item_policies p
            JOIN payroll_items pi ON pi.id = p.payroll_item_id
            WHERE (@itemId IS NULL OR p.payroll_item_id = @itemId)
            ORDER BY pi.manual_sort_code ASC NULLS LAST, pi.name_ar, pi.code,
                p.effective_from DESC
            """, new { itemId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> SaveItemPolicyAsync(PayrollItemPolicy policy, Guid? userId,
        CancellationToken ct = default)
    {
        if (policy.EffectiveTo is not null && policy.EffectiveTo < policy.EffectiveFrom)
            throw new ArgumentException("Payroll item policy effective range is invalid.", nameof(policy));
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // إحلال للأمام: فترة قائمة بدأت قبل الجديدة وتغطي تاريخ بدايتها تُغلق
        // في اليوم السابق (بلا حذف)؛ وفترة بنفس تاريخ البدء لا تُمسّ (تحديث موضعي).
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_item_policies
            SET effective_to = @closedTo, updated_by = @userId, updated_at = now(),
                version = version + 1
            WHERE payroll_item_id = @PayrollItemId
              AND effective_from < @EffectiveFrom
              AND (effective_to IS NULL OR effective_to >= @EffectiveFrom)
            """, new
        {
            policy.PayrollItemId, policy.EffectiveFrom,
            closedTo = policy.EffectiveFrom.AddDays(-1), userId
        }, tx, cancellationToken: ct));
        var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_item_policies
                (id, payroll_item_id, method, parameters, formula_code,
                 effective_from, effective_to, is_active,
                 missing_day_as_absence, only_time_managed,
                 exclude_weekends, exclude_approved_leaves,
                 created_by, updated_by)
            VALUES (COALESCE(NULLIF(@Id, '00000000-0000-0000-0000-000000000000'),
                             gen_random_uuid()),
                    @PayrollItemId, @Method, CAST(@Parameters AS jsonb), @FormulaCode,
                    @EffectiveFrom, @EffectiveTo, @IsActive,
                    @MissingDayAsAbsence, @OnlyTimeManaged,
                    @ExcludeWeekends, @ExcludeApprovedLeaves,
                    @userId, @userId)
            ON CONFLICT (payroll_item_id, effective_from) DO UPDATE
                SET method = EXCLUDED.method, parameters = EXCLUDED.parameters,
                    formula_code = EXCLUDED.formula_code,
                    effective_to = EXCLUDED.effective_to, is_active = EXCLUDED.is_active,
                    missing_day_as_absence = EXCLUDED.missing_day_as_absence,
                    only_time_managed = EXCLUDED.only_time_managed,
                    exclude_weekends = EXCLUDED.exclude_weekends,
                    exclude_approved_leaves = EXCLUDED.exclude_approved_leaves,
                    updated_by = @userId, updated_at = now(),
                    version = payroll_item_policies.version + 1
            RETURNING id
            """, new
        {
            policy.Id, policy.PayrollItemId, policy.Method,
            Parameters = string.IsNullOrWhiteSpace(policy.Parameters) ? "{}" : policy.Parameters,
            policy.FormulaCode, policy.EffectiveFrom, policy.EffectiveTo, policy.IsActive,
            policy.MissingDayAsAbsence, policy.OnlyTimeManaged,
            policy.ExcludeWeekends, policy.ExcludeApprovedLeaves, userId
        }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task SetItemPolicyActiveAsync(Guid policyId, bool isActive, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_item_policies
            SET is_active = @isActive, updated_by = @userId, updated_at = now(),
                version = version + 1
            WHERE id = @policyId
            """, new { policyId, isActive, userId }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }
}
