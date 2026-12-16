using Dapper;
using Npgsql;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// قفل الشفت (بنود صاحب المشروع): أي سند قبض أو صرف أو مصروف يتسجل في يومه،
/// فممنوع تسجيل مستند بتاريخ قديم يقع داخل نافذة شفت مقفول لنفس الفرع — التاريخ
/// القديم داخل شفت مقفول يغيّر عدّاً اتقفل وفرقاً اترحّل. المستند بتاريخ اليوم
/// مسموح دائماً (يتسجل في يومه ويدخل الشفت المفتوح الحالي)، والتاريخ القديم
/// الذي لا يقع داخل أي شفت مقفول (قبل بدء الشفتات مثلاً) لا يمنعه هذا القفل.
/// </summary>
internal static class ShiftLockGuard
{
    public static async Task EnsureDocDateNotInClosedShiftAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, DateTime docDate, CancellationToken ct)
    {
        var date = docDate.Date;
        if (date >= DateTime.Today) return;
        var locked = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM cashier_shifts
                WHERE branch_id = @branchId AND status = 'closed'
                  AND opened_at::date <= @date AND closed_at::date >= @date)
            """, new { branchId, date }, tx, cancellationToken: ct));
        if (locked)
            throw new ValidationAppException("validation.shift_doc_date_locked");
    }
}
