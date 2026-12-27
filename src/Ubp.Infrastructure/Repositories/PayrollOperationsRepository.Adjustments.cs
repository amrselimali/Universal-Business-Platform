using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تسويات المرتبات (0303): قراءة الحساب، وسجل بفلاتر، ودورة الحالة
/// (مسودة → معتمدة → محسوبة، أو معتمدة → ملغاة)، مع سطر تدقيق لكل حركة.
/// الحساب يقرأ المعتمدة فقط، ومعها المحسوبة في الدورة نفسها فقط (إعادة حساب
/// الدورة لا تفقد تسوياتها)، فلا تدخل تسوية محسوبة في دورة أخرى أبداً.
/// </summary>
public sealed partial class PayrollOperationsRepository
{
    private const string AdjustmentSelect = """
        SELECT a.id AS Id, a.employee_id AS EmployeeId, a.payroll_item_id AS PayrollItemId,
            a.amount AS Amount, a.effective_date AS EffectiveDate, a.is_taxable AS IsTaxable,
            a.is_insurable AS IsInsurable, a.status AS Status, a.reason AS Reason,
            a.created_by AS CreatedBy, a.created_at AS CreatedAt,
            a.calculated_in_run_id AS CalculatedInRunId, a.calculated_at AS CalculatedAt,
            a.cancelled_at AS CancelledAt, a.cancelled_by AS CancelledBy,
            e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr,
            b.name_ar AS EmployeeBranchName,
            pi.code AS ItemCode, pi.name_ar AS ItemNameAr,
            pr.salary_from AS RunSalaryFrom, pr.salary_to AS RunSalaryTo
        FROM payroll_adjustments a
        JOIN employees e ON e.id = a.employee_id
        LEFT JOIN branches b ON b.id = e.branch_id
        LEFT JOIN payroll_items pi ON pi.id = a.payroll_item_id
        LEFT JOIN payroll_runs pr ON pr.id = a.calculated_in_run_id
        """;

    /// <summary>تسويات الحساب حتى نهاية الفترة: المعتمدة ولو سريانها قبل بدايتها
    /// (معلّقة لم تدخل دورة سابقة فتدخل أول دورة تقدر تؤثر فيها ولا تضيع)،
    /// ومعها المحسوبة في الدورة الممرَّرة نفسها. السارية بعد النهاية تنتظر دورتها.</summary>
    public async Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(DateOnly from, DateOnly to,
        Guid? employeeId = null, Guid? includeCalculatedRunId = null, CancellationToken ct = default)
    {
        ValidateRange(from, to);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAdjustment>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, payroll_item_id AS PayrollItemId,
                amount AS Amount, effective_date AS EffectiveDate, is_taxable AS IsTaxable,
                is_insurable AS IsInsurable, status AS Status, reason AS Reason,
                calculated_in_run_id AS CalculatedInRunId
            FROM payroll_adjustments
            WHERE effective_date <= @to
              AND (@employeeId::uuid IS NULL OR employee_id = @employeeId::uuid)
              AND (lower(status) = 'approved'
                   OR (lower(status) = 'calculated'
                       AND calculated_in_run_id IS NOT NULL
                       AND calculated_in_run_id = @runId::uuid))
            ORDER BY effective_date, employee_id
            """, new { from, to, employeeId, runId = includeCalculatedRunId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PayrollAdjustment?> GetAdjustmentAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QueryFirstOrDefaultAsync<PayrollAdjustment>(new CommandDefinition(
            $"{AdjustmentSelect} WHERE a.id = @id", new { id }, cancellationToken: ct));
    }

    /// <summary>سجل التسويات بفلاتر الموظف/البند/الحالة/فترة السريان (شاشة السجل).</summary>
    public async Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(
        PayrollAdjustmentFilter filter, CancellationToken ct = default)
    {
        var conditions = new List<string>
        {
            "a.effective_date >= @from", "a.effective_date <= @to",
            // سجل الشاشة يحجب موظفي الإدارة العليا بلا صلاحية — 0326.
            "(@canViewSenior OR NOT e.is_senior_management)"
        };
        if (filter.EmployeeId is not null) conditions.Add("a.employee_id = @employeeId");
        if (filter.PayrollItemId is not null) conditions.Add("a.payroll_item_id = @itemId");
        if (!string.IsNullOrWhiteSpace(filter.Status)) conditions.Add("lower(a.status) = lower(@status)");
        var sql = $"{AdjustmentSelect} WHERE {string.Join(" AND ", conditions)}"
                  + " ORDER BY a.effective_date DESC, a.created_at DESC, a.id LIMIT @limit";
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAdjustment>(new CommandDefinition(sql, new
        {
            from = filter.From ?? DateOnly.MinValue, to = filter.To ?? DateOnly.MaxValue,
            employeeId = filter.EmployeeId, itemId = filter.PayrollItemId, status = filter.Status,
            limit = filter.Limit <= 0 ? 500 : Math.Min(filter.Limit, 2000),
            canViewSenior = CanViewSenior
        }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateAdjustmentAsync(PayrollAdjustment adjustment,
        Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default)
    {
        if (adjustment.Amount == 0) throw new ArgumentOutOfRangeException(nameof(adjustment.Amount));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            WITH ins AS (
                INSERT INTO payroll_adjustments
                    (id, employee_id, payroll_item_id, amount, effective_date, is_taxable,
                     is_insurable, status, reason, created_by, created_at)
                VALUES (@Id, @EmployeeId, @PayrollItemId, @Amount, @EffectiveDate,
                    @IsTaxable, @IsInsurable, @Status, @Reason, @ActorUserId, now())
                RETURNING id, employee_id, payroll_item_id, amount, effective_date, status, reason
            ), aud AS (
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_user_id, actor_name, new_data)
                SELECT id, 'created', @ActorUserId, @ActorName,
                    jsonb_build_object('employee_id', employee_id, 'payroll_item_id', payroll_item_id,
                        'amount', amount, 'effective_date', effective_date, 'status', status,
                        'reason', reason)
                FROM ins RETURNING adjustment_id
            )
            SELECT adjustment_id FROM aud;
            """, new
        {
            adjustment.Id, adjustment.EmployeeId, adjustment.PayrollItemId, adjustment.Amount,
            adjustment.EffectiveDate, adjustment.IsTaxable, adjustment.IsInsurable,
            Status = PayrollAdjustmentStatuses.Draft,
            Reason = adjustment.Reason ?? "",
            ActorUserId = actorUserId, ActorName = actorName
        }, cancellationToken: ct));
    }

    /// <summary>تعديل مسودة فقط؛ صف معتمد أو محسوب أو ملغى لا يُعدَّل (يعيد false).</summary>
    public async Task<bool> UpdateAdjustmentAsync(PayrollAdjustment adjustment,
        Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default)
    {
        if (adjustment.Amount == 0) throw new ArgumentOutOfRangeException(nameof(adjustment.Amount));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            WITH upd AS (
                UPDATE payroll_adjustments
                SET amount = @Amount, payroll_item_id = @PayrollItemId,
                    effective_date = @EffectiveDate, is_taxable = @IsTaxable,
                    is_insurable = @IsInsurable, reason = @Reason, version = version + 1
                WHERE id = @Id AND lower(status) = 'draft'
                RETURNING id, employee_id, payroll_item_id, amount, effective_date, status, reason
            ), aud AS (
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_user_id, actor_name, new_data)
                SELECT id, 'updated', @ActorUserId, @ActorName,
                    jsonb_build_object('payroll_item_id', payroll_item_id, 'amount', amount,
                        'effective_date', effective_date, 'status', status, 'reason', reason)
                FROM upd RETURNING adjustment_id
            )
            SELECT count(*)::int FROM aud;
            """, new
        {
            adjustment.Id, adjustment.PayrollItemId, adjustment.Amount, adjustment.EffectiveDate,
            adjustment.IsTaxable, adjustment.IsInsurable, Reason = adjustment.Reason ?? "",
            ActorUserId = actorUserId, ActorName = actorName
        }, cancellationToken: ct)) > 0;
    }

    /// <summary>حذف مسودة أو ملغاة فقط (المعتمدة والمحسوبة لا تُحذف)، ويبقى سطر التدقيق بعد الحذف.</summary>
    public async Task<bool> DeleteAdjustmentAsync(Guid id, Guid? actorUserId = null,
        string? actorName = null, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            WITH del AS (
                DELETE FROM payroll_adjustments
                WHERE id = @id AND lower(status) IN ('draft', 'cancelled')
                RETURNING id, employee_id, payroll_item_id, amount, effective_date, reason, status
            ), aud AS (
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_user_id, actor_name, old_data)
                SELECT id, 'deleted', @ActorUserId, @ActorName,
                    jsonb_build_object('employee_id', employee_id, 'payroll_item_id', payroll_item_id,
                        'amount', amount, 'effective_date', effective_date, 'reason', reason,
                        'status', status)
                FROM del RETURNING adjustment_id
            )
            SELECT count(*)::int FROM aud;
            """, new { id, ActorUserId = actorUserId, ActorName = actorName }, cancellationToken: ct)) > 0;
    }

    public async Task<bool> ApproveAdjustmentAsync(Guid id, Guid? actorUserId = null,
        string? actorName = null, CancellationToken ct = default) =>
        await MoveAdjustmentStatusAsync(id, PayrollAdjustmentStatuses.Approved,
            PayrollAdjustmentAuditActions.Approved, actorUserId, actorName, ct);

    /// <summary>إلغاء معتمد قبل الحساب فقط؛ المحسوبة لا تُلغى (تعود بالدورة التي حسبتها).</summary>
    public async Task<bool> CancelAdjustmentAsync(Guid id, Guid? actorUserId = null,
        string? actorName = null, CancellationToken ct = default) =>
        await MoveAdjustmentStatusAsync(id, PayrollAdjustmentStatuses.Cancelled,
            PayrollAdjustmentAuditActions.Cancelled, actorUserId, actorName, ct);

    private async Task<bool> MoveAdjustmentStatusAsync(Guid id, string targetStatus, string auditAction,
        Guid? actorUserId, string? actorName, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            WITH upd AS (
                UPDATE payroll_adjustments
                SET status = @targetStatus,
                    cancelled_at = CASE WHEN @targetStatus = 'cancelled' THEN now() ELSE cancelled_at END,
                    cancelled_by = CASE WHEN @targetStatus = 'cancelled' THEN @ActorUserId::uuid ELSE cancelled_by END
                WHERE id = @id
                  AND ((@targetStatus = 'approved' AND lower(status) = 'draft')
                       OR (@targetStatus = 'cancelled' AND lower(status) = 'approved'))
                RETURNING id, status
            ), aud AS (
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_user_id, actor_name, new_data)
                SELECT id, @auditAction, @ActorUserId, @ActorName,
                    jsonb_build_object('status', status)
                FROM upd RETURNING adjustment_id
            )
            SELECT count(*)::int FROM aud;
            """, new
        {
            id, targetStatus, auditAction, ActorUserId = actorUserId, ActorName = actorName
        }, cancellationToken: ct)) > 0;
    }

    /// <summary>
    /// تعليم التسويات التي دخلت الحساب: calculated + رقم الدورة. شرط المعتمدة فقط
    /// حتى لا يُعاد تعليم صف مرّ من دورة أخرى. يُسجَّل سطر تدقيق لكل تسوية.
    /// </summary>
    public async Task<int> MarkAdjustmentsCalculatedAsync(IReadOnlyCollection<Guid> ids, Guid runId,
        CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            WITH upd AS (
                UPDATE payroll_adjustments
                SET status = 'calculated', calculated_in_run_id = @runId, calculated_at = now()
                WHERE id = ANY(@ids) AND lower(status) = 'approved'
                RETURNING id, employee_id, amount
            ), aud AS (
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_name, payroll_run_id, new_data)
                SELECT id, 'calculated', 'engine', @runId,
                    jsonb_build_object('employee_id', employee_id, 'amount', amount, 'status', 'calculated')
                FROM upd RETURNING adjustment_id
            )
            SELECT count(*)::int FROM aud;
            """, new { ids = ids.ToArray(), runId }, cancellationToken: ct));
    }

    /// <summary>
    /// إلغاء دورة بعد حسابها: تسوياتها التي حسبتها (calculated_in_run_id = الدورة)
    /// ترجع مسودة وتُفرَّغ حقول الحساب، وتُسجَّل حركة returned_to_draft برقم الدورة.
    /// تسويات أي دورة أخرى لا تُلمس (الشرط على رقم الدورة).
    /// </summary>
    public async Task<int> ReleaseAdjustmentsFromRunAsync(Guid runId, Guid? actorUserId = null,
        string? actorName = null, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            WITH upd AS (
                UPDATE payroll_adjustments
                SET status = 'draft', calculated_in_run_id = NULL, calculated_at = NULL
                WHERE calculated_in_run_id = @runId AND lower(status) = 'calculated'
                RETURNING id, employee_id, amount
            ), aud AS (
                INSERT INTO payroll_adjustment_audit
                    (adjustment_id, action, actor_user_id, actor_name, payroll_run_id, old_data, new_data)
                SELECT id, 'returned_to_draft', @ActorUserId, @ActorName, @runId,
                    jsonb_build_object('status', 'calculated', 'payroll_run_id', @runId),
                    jsonb_build_object('status', 'draft', 'employee_id', employee_id, 'amount', amount)
                FROM upd RETURNING adjustment_id
            )
            SELECT count(*)::int FROM aud;
            """, new { runId, ActorUserId = actorUserId, ActorName = actorName }, cancellationToken: ct));
    }

    /// <summary>سجل تدقيق تسوية واحدة، الأحدث أولاً (0303).</summary>
    public async Task<IReadOnlyList<PayrollAdjustmentAuditRow>> ListAdjustmentAuditAsync(
        Guid adjustmentId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollAdjustmentAuditRow>(new CommandDefinition("""
            SELECT id AS Id, adjustment_id AS AdjustmentId, action AS Action,
                actor_user_id AS ActorUserId, actor_name AS ActorName,
                payroll_run_id AS PayrollRunId, created_at AS CreatedAt,
                COALESCE(new_data->>'amount', old_data->>'amount')::numeric AS Amount,
                COALESCE(new_data->>'reason', old_data->>'reason') AS Reason
            FROM payroll_adjustment_audit
            WHERE adjustment_id = @adjustmentId
            ORDER BY created_at DESC
            """, new { adjustmentId }, cancellationToken: ct));
        return rows.ToList();
    }
}
