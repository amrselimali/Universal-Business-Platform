using Dapper;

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
}
