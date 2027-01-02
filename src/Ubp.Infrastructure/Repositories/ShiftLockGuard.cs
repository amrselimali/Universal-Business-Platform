using Dapper;
using Ubp.Core.Models;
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

    /// <summary>
    /// عملية فائتة (0380): الشفت المستهدف صراحةً يجب أن يكون مغلقاً
    /// ومراجعته معلقة ومن نفس فرع العملية، ويُقفل صفه حتى لا يعتمد
    /// مراجعته أثناء الإضافة. يعيد يوم الشفت تاريخاً للمستند.
    /// </summary>
    public static async Task<DateTime> EnsureMissedShiftAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid shiftId,
        Guid branchId, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(Guid BranchId,
            string Status, string ReviewStatus, DateTimeOffset OpenedAt)>(
            new CommandDefinition("""
                SELECT branch_id AS BranchId, status AS Status,
                       review_status AS ReviewStatus, opened_at AS OpenedAt
                FROM cashier_shifts WHERE id = @shiftId FOR UPDATE
                """, new { shiftId }, tx, cancellationToken: ct));
        if (row.BranchId == Guid.Empty || row.BranchId != branchId
            || row.Status != ShiftStatuses.Closed
            || row.ReviewStatus != ShiftReviewStatuses.Pending)
            throw new ValidationAppException("validation.missed_shift_not_pending");
        return row.OpenedAt.ToLocalTime().Date;
    }
}
