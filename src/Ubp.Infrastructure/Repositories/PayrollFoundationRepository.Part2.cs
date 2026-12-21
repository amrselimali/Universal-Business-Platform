using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollFoundationRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollFoundationRepository
{
    public async Task<Guid> UpsertFieldSettingAsync(PayrollEmployeeFieldSetting setting,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(setting.FieldCode))
            throw new ArgumentException("Field code is required.", nameof(setting));
        if (!setting.IsVisible && setting.IsRequired)
            throw new ArgumentException("A field cannot be hidden and required at the same time.", nameof(setting));
        if (setting.EffectiveTo is not null && setting.EffectiveTo < setting.EffectiveFrom)
            throw new ArgumentException("Field setting effective range is invalid.", nameof(setting));

        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM company_employee_field_settings
            WHERE field_code = @FieldCode AND company_id IS NOT DISTINCT FROM @CompanyId
            """, new { setting.FieldCode, setting.CompanyId }, transaction, cancellationToken: ct));
        var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO company_employee_field_settings
                (id, company_id, field_code, is_visible, is_required, effective_from, effective_to, version)
            VALUES (@Id, @CompanyId, @FieldCode, @IsVisible, @IsRequired,
                    @EffectiveFrom, @EffectiveTo, 1)
            RETURNING id
            """, new
        {
            Id = setting.Id == Guid.Empty ? Guid.NewGuid() : setting.Id, setting.CompanyId,
            setting.FieldCode, setting.IsVisible, setting.IsRequired,
            setting.EffectiveFrom, setting.EffectiveTo
        }, transaction, cancellationToken: ct));
        await transaction.CommitAsync(ct);
        return id;
    }

    public async Task<IReadOnlyList<PayrollCostCenterAllocation>> ListCostCenterAllocationsAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollCostCenterAllocation>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, branch_id AS BranchId,
                   cost_center_id AS CostCenterId, allocation_percent AS AllocationPercent,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo
            FROM employee_cost_centers
            WHERE employee_id = @employeeId AND (effective_to IS NULL OR effective_to >= current_date)
            ORDER BY branch_id, cost_center_id
            """, new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// إغلاق التوزيعات السارية (أمس) ثم إضافة التوزيعات الجديدة بتاريخ سريانها.
    /// لا يُحذف أي صف تاريخي، فلا تفقد الدورات السابقة توزيعها.
    /// </summary>
    public async Task<int> ReplaceCostCenterAllocationsAsync(Guid employeeId,
        IReadOnlyCollection<PayrollCostCenterAllocation> allocations, CancellationToken ct = default)
    {
        var items = allocations.ToArray();
        if (items.Any(x => x.AllocationPercent is <= 0 or > 100))
            throw new ArgumentOutOfRangeException(nameof(allocations),
                "Cost center allocation percent must be within (0, 100].");

        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);

        var effectiveFrom = items.Length > 0
            ? items.Min(x => x.EffectiveFrom)
            : DateOnly.FromDateTime(DateTime.Today);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_cost_centers
            SET effective_to = @closingDate
            WHERE employee_id = @employeeId
              AND (effective_to IS NULL OR effective_to > @closingDate)
            """, new { employeeId, closingDate = effectiveFrom.AddDays(-1) },
            transaction, cancellationToken: ct));

        foreach (var item in items)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_cost_centers
                    (id, employee_id, branch_id, cost_center_id, allocation_percent,
                     effective_from, effective_to)
                VALUES (@Id, @EmployeeId, @BranchId, @CostCenterId, @AllocationPercent,
                        @EffectiveFrom, @EffectiveTo)
                """, new
            {
                Id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id,
                EmployeeId = employeeId, item.BranchId, item.CostCenterId,
                item.AllocationPercent, item.EffectiveFrom, item.EffectiveTo
            }, transaction, cancellationToken: ct));
        }

        await transaction.CommitAsync(ct);
        return items.Length;
    }

    public async Task<IReadOnlyList<PayrollPaymentSetting>> ListPaymentSettingsAsync(Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPaymentSetting>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, payment_method_code AS PaymentMethodCode,
                   treasury_method_id AS TreasuryMethodId,
                   amount AS Amount, percentage AS Percentage,
                   account_reference AS AccountReference,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo
            FROM employee_payment_settings
            WHERE employee_id = @employeeId AND (effective_to IS NULL OR effective_to >= current_date)
            ORDER BY payment_method_code
            """, new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<int> ReplacePaymentSettingsAsync(Guid employeeId,
        IReadOnlyCollection<PayrollPaymentSetting> settings, CancellationToken ct = default)
    {
        var items = settings.ToArray();
        if (items.Any(x => x.Amount is null && x.Percentage is null))
            throw new ArgumentException("Every payment setting needs an amount or a percentage.",
                nameof(settings));

        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);

        var effectiveFrom = items.Length > 0
            ? items.Min(x => x.EffectiveFrom)
            : DateOnly.FromDateTime(DateTime.Today);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_payment_settings
            SET effective_to = @closingDate
            WHERE employee_id = @employeeId
              AND (effective_to IS NULL OR effective_to > @closingDate)
            """, new { employeeId, closingDate = effectiveFrom.AddDays(-1) },
            transaction, cancellationToken: ct));

        foreach (var item in items)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_payment_settings
                    (id, employee_id, payment_method_code, treasury_method_id, amount, percentage,
                     account_reference, effective_from, effective_to)
                VALUES (@Id, @EmployeeId, @PaymentMethodCode, @TreasuryMethodId, @Amount, @Percentage,
                        @AccountReference, @EffectiveFrom, @EffectiveTo)
                """, new
            {
                Id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id,
                EmployeeId = employeeId, item.PaymentMethodCode, item.TreasuryMethodId,
                item.Amount, item.Percentage,
                item.AccountReference, item.EffectiveFrom, item.EffectiveTo
            }, transaction, cancellationToken: ct));
        }

        await transaction.CommitAsync(ct);
        return items.Length;
    }
    public async Task<IReadOnlyList<PayrollEmployeeFieldSetting>> ListFieldSettingsAsync(Guid? companyId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollEmployeeFieldSetting>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, field_code AS FieldCode,
                   is_visible AS IsVisible, is_required AS IsRequired,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo, version AS Version
            FROM company_employee_field_settings
            WHERE company_id IS NOT DISTINCT FROM @companyId
            ORDER BY field_code
            """, new { companyId }, cancellationToken: ct));
        return rows.ToList();
    }
    public async Task EnsureProfileAsync(Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_employee_profiles (employee_id, status)
            VALUES (@employeeId, 'draft')
            ON CONFLICT (employee_id) DO NOTHING
            """, new { employeeId }, cancellationToken: ct));
    }


    // ===== إعدادات السداد: إدارة سطر بسطر (شاشة ملف الموظف) =====

    public async Task<IReadOnlyList<PayrollPaymentSetting>> ListAllPaymentSettingsAsync(
        Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPaymentSetting>(new CommandDefinition("""
            SELECT id AS Id, employee_id AS EmployeeId, payment_method_code AS PaymentMethodCode,
                   treasury_method_id AS TreasuryMethodId,
                   amount AS Amount, percentage AS Percentage,
                   account_reference AS AccountReference,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo
            FROM employee_payment_settings
            WHERE employee_id = @employeeId
              AND (@canViewSenior OR NOT EXISTS (SELECT 1 FROM employees se
                    WHERE se.id = @employeeId AND se.is_senior_management))
            ORDER BY effective_from DESC, payment_method_code
            """, new { employeeId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> SavePaymentSettingAsync(PayrollPaymentSetting setting,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        if (setting.Id == Guid.Empty)
        {
            var id = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_payment_settings
                    (id, employee_id, payment_method_code, treasury_method_id, amount, percentage,
                     account_reference, effective_from, effective_to)
                VALUES (@id, @employeeId, @method, @methodId, @amount, @percentage, @reference,
                        @from, @to)
                """, new
            {
                id, employeeId = setting.EmployeeId, methodId = setting.TreasuryMethodId,
                method = setting.PaymentMethodCode.Trim(), setting.Amount, setting.Percentage,
                reference = string.IsNullOrWhiteSpace(setting.AccountReference)
                    ? null : setting.AccountReference.Trim(),
                from = setting.EffectiveFrom, to = setting.EffectiveTo
            }, cancellationToken: ct));
            return id;
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_payment_settings
            SET payment_method_code = @method, treasury_method_id = @methodId,
                amount = @amount, percentage = @percentage,
                account_reference = @reference, effective_from = @from, effective_to = @to
            WHERE id = @id AND employee_id = @employeeId
            """, new
        {
            id = setting.Id, employeeId = setting.EmployeeId, methodId = setting.TreasuryMethodId,
            method = setting.PaymentMethodCode.Trim(), setting.Amount, setting.Percentage,
            reference = string.IsNullOrWhiteSpace(setting.AccountReference)
                ? null : setting.AccountReference.Trim(),
            from = setting.EffectiveFrom, to = setting.EffectiveTo
        }, cancellationToken: ct));
        return setting.Id;
    }

    public async Task<Guid?> DeletePaymentSettingAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "DELETE FROM employee_payment_settings WHERE id = @id RETURNING employee_id",
            new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollPaymentSetting>> ListPaymentSettingsForEmployeesAsync(
        IReadOnlyCollection<Guid> employeeIds, DateOnly asOf, CancellationToken ct = default)
    {
        if (employeeIds.Count == 0) return Array.Empty<PayrollPaymentSetting>();
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPaymentSetting>(new CommandDefinition("""
            SELECT s.id AS Id, s.employee_id AS EmployeeId,
                   s.payment_method_code AS PaymentMethodCode,
                   s.treasury_method_id AS TreasuryMethodId,
                   s.amount AS Amount, s.percentage AS Percentage,
                   s.account_reference AS AccountReference,
                   s.effective_from AS EffectiveFrom, s.effective_to AS EffectiveTo,
                   m.name_ar AS MethodNameAr, t.name_ar AS TreasuryName
            FROM employee_payment_settings s
            -- المعرّف أولاً (0314)؛ والصف القديم بلا معرّف يُحلّ بكوده كما كان.
            LEFT JOIN LATERAL (
                SELECT mm.id, mm.name_ar, mm.treasury_id
                FROM treasury_methods mm
                WHERE (s.treasury_method_id IS NOT NULL AND mm.id = s.treasury_method_id)
                   OR (s.treasury_method_id IS NULL AND mm.code = s.payment_method_code)
                ORDER BY mm.id
                LIMIT 1
            ) m ON true
            LEFT JOIN treasuries t ON t.id = m.treasury_id
            WHERE s.employee_id = ANY(@ids) AND s.effective_from <= @asOf
              AND (s.effective_to IS NULL OR s.effective_to >= @asOf)
            ORDER BY s.employee_id, s.payment_method_code
            """, new { ids = employeeIds.ToArray(), asOf }, cancellationToken: ct));
        return rows.ToList();
    }

}
