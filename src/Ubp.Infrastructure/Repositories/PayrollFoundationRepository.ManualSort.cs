using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء الكود اليدوي (0289) من PayrollFoundationRepository.</summary>
public sealed partial class PayrollFoundationRepository
{
    /// <summary>
    /// حفظ/مسح الكود اليدوي لترتيب الموظف في الكشوف على جدول employees.
    /// التكرار مسموح (لا قيد تفرد) والترتيب الثانوي عند التساوي بالكود
    /// الحالي؛ والفارغ يعني ظهور الموظف بعد المرقّمين.
    /// </summary>
    public async Task UpdateManualSortCodeAsync(Guid employeeId, string? manualSortCode,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employees SET manual_sort_code = @manualSortCode WHERE id = @employeeId
            """, new { employeeId, manualSortCode }, cancellationToken: ct));
    }

    /// <summary>تصنيفات صرف المرتبات النشطة (0377) مرتبة بالاسم.</summary>
    public async Task<IReadOnlyList<PayrollPaymentCategory>> ListPaymentCategoriesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollPaymentCategory>(new CommandDefinition("""
            SELECT id AS Id, name AS Name, is_active AS IsActive
            FROM payroll_payment_categories WHERE is_active ORDER BY name
            """, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SavePaymentCategoryAsync(PayrollPaymentCategory category,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        if (category.Id == Guid.Empty) category.Id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_payment_categories (id, name, is_active)
            VALUES (@Id, @Name, @IsActive)
            ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name,
                is_active = EXCLUDED.is_active, updated_at = now()
            """, category, cancellationToken: ct));
        return category.Id;
    }

    public async Task<Guid?> GetEmployeePaymentCategoryAsync(Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT payment_category_id FROM employees WHERE id = @employeeId",
            new { employeeId }, cancellationToken: ct));
    }

    public async Task SetEmployeePaymentCategoryAsync(Guid employeeId, Guid? categoryId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE employees SET payment_category_id = @categoryId WHERE id = @employeeId",
            new { employeeId, categoryId }, cancellationToken: ct));
    }
}
