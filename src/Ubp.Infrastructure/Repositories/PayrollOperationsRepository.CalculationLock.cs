using Dapper;
using Npgsql;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قفل حساب المرتبات قبل بدء حساب أي دورة.</summary>
public sealed partial class PayrollOperationsRepository
{
    /// <summary>
    /// قفل استشاري على مستوى الجلسة لحساب المرتبات كله، يُؤخذ قبل حساب
    /// أي دورة ويبقى حتى نهايته: دورتان متزامنتان لا تقرآن نفس التسوية
    /// المعتمدة فتحسبانها مرتين (التعليم بعد الحساب وحده لا يمنع السباق).
    /// الاتصال يبقى مفتوحاً مع القفل، والتخلص منه يحرّره.
    /// </summary>
    public async Task<IAsyncDisposable?> TryAcquirePayrollCalculationLockAsync(
        CancellationToken ct = default)
    {
        var connection = await _factory.OpenAsync(ct);
        try
        {
            var acquired = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    "SELECT pg_try_advisory_lock(hashtext('ubp_payroll_calculation'))",
                    cancellationToken: ct));
            if (!acquired)
            {
                await connection.DisposeAsync();
                return null;
            }
            return new PayrollCalculationLock(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class PayrollCalculationLock(NpgsqlConnection connection)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await connection.ExecuteAsync(
                    "SELECT pg_advisory_unlock(hashtext('ubp_payroll_calculation'))");
            }
            catch
            {
                // إغلاق الاتصال نفسه يحرّر قفل الجلسة إن تعذّر الفك الصريح.
            }
            await connection.DisposeAsync();
        }
    }

}
