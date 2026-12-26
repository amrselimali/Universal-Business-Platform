using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>علامات Audit المحفوظة لصفوف تقرير الشفت — 0317.</summary>
    Task<IReadOnlyList<ShiftAuditMark>> ListShiftAuditMarksAsync(Guid shiftId,
        CancellationToken ct = default);
    /// <summary>
    /// حفظ/إلغاء علامة Audit فوراً؛ يُقبل لأي شفت مغلق لم تُعتمد مراجعته
    /// بعد (pending أو قيمة قديمة none)، وبعد الاعتماد تُرفض أي محاولة تعديل.
    /// </summary>
    Task<ShiftAuditMark> SetShiftAuditMarkAsync(Guid shiftId, string section, string rowKey,
        bool isMarked, Guid userId, CancellationToken ct = default);
}

public sealed partial class TreasuryRepository
{
    private const string ShiftAuditMarkSelect = """
        SELECT m.id AS Id, m.shift_id AS ShiftId, m.section AS Section,
               m.row_key AS RowKey, m.is_marked AS IsMarked,
               m.marked_by AS MarkedBy, u.username AS MarkedByName,
               m.marked_at AS MarkedAt
        FROM shift_audit_marks m
        LEFT JOIN users u ON u.id = m.marked_by
        """;

    public async Task<IReadOnlyList<ShiftAuditMark>> ListShiftAuditMarksAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<ShiftAuditMark>(new CommandDefinition(
            ShiftAuditMarkSelect + " WHERE m.shift_id = @shiftId",
            new { shiftId }, cancellationToken: ct))).ToList();
    }

    public async Task<ShiftAuditMark> SetShiftAuditMarkAsync(Guid shiftId, string section,
        string rowKey, bool isMarked, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // قفل صف الشفت يمنع سباقاً مع اعتماد المراجعة في نفس اللحظة.
        var shift = await connection.QuerySingleOrDefaultAsync<(string Status, string ReviewStatus)>(
            new CommandDefinition(
                "SELECT status, review_status FROM cashier_shifts WHERE id = @shiftId FOR UPDATE",
                new { shiftId }, tx, cancellationToken: ct));
        if (shift.Status is null)
            throw new NotFoundAppException();
        if (shift.Status == ShiftStatuses.Closed &&
            shift.ReviewStatus == ShiftReviewStatuses.Reviewed)
            throw new ValidationAppException("validation.shift_audit_locked");
        if (!ShiftReviewStatuses.IsAuditEditable(shift.Status, shift.ReviewStatus))
            throw new ValidationAppException("validation.shift_audit_not_under_review");

        var mark = await connection.QuerySingleAsync<ShiftAuditMark>(new CommandDefinition("""
            INSERT INTO shift_audit_marks (shift_id, section, row_key, is_marked,
                                           marked_by, marked_at)
            VALUES (@shiftId, @section, @rowKey, @isMarked, @userId, now())
            ON CONFLICT (shift_id, section, row_key) DO UPDATE
            SET is_marked = EXCLUDED.is_marked, marked_by = EXCLUDED.marked_by,
                marked_at = EXCLUDED.marked_at, updated_at = now()
            RETURNING id AS Id, shift_id AS ShiftId, section AS Section,
                      row_key AS RowKey, is_marked AS IsMarked,
                      marked_by AS MarkedBy, NULL::text AS MarkedByName,
                      marked_at AS MarkedAt
            """, new { shiftId, section, rowKey, isMarked, userId }, tx,
            cancellationToken: ct));
        mark.MarkedByName = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT username FROM users WHERE id = @userId", new { userId }, tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return mark;
    }

    /// <summary>
    /// توزيع علامات Audit المحفوظة على صفوف التقرير بهوياتها الثابتة —
    /// لأي شفت مغلق فعلياً؛ المفتوح لا تُحمَّل علاماته أصلاً.
    /// </summary>
    private async Task ApplyShiftAuditMarksAsync(ShiftReport report, CancellationToken ct)
    {
        if (!ShiftReviewStatuses.IsAuditVisible(
                report.Shift.Status, report.Shift.ReviewStatus))
            return;
        var marks = await ListShiftAuditMarksAsync(report.Shift.Id, ct);
        if (marks.Count == 0) return;
        var byKey = marks.ToDictionary(m => (m.Section, m.RowKey));

        foreach (var line in report.Lines)
            if (line.AuditKey is { } key &&
                byKey.TryGetValue((ShiftAuditSections.Collections, key), out var mark))
            {
                line.AuditMarked = mark.IsMarked;
                line.AuditMarkedByName = mark.MarkedByName;
                line.AuditMarkedAt = mark.MarkedAt;
            }
        foreach (var expense in report.Expenses)
            if (expense.AuditKey is { } key &&
                byKey.TryGetValue((ShiftAuditSections.Expenses, key), out var mark))
            {
                expense.AuditMarked = mark.IsMarked;
                expense.AuditMarkedByName = mark.MarkedByName;
                expense.AuditMarkedAt = mark.MarkedAt;
            }
        foreach (var count in report.CashCounts)
            if (byKey.TryGetValue((ShiftAuditSections.CashCounts,
                    "treasury:" + count.TreasuryId), out var mark))
            {
                count.AuditMarked = mark.IsMarked;
                count.AuditMarkedByName = mark.MarkedByName;
                count.AuditMarkedAt = mark.MarkedAt;
            }
        foreach (var meter in report.Meters)
            if (byKey.TryGetValue((ShiftAuditSections.Meters,
                    "meter:" + meter.AssetId), out var mark))
            {
                meter.AuditMarked = mark.IsMarked;
                meter.AuditMarkedByName = mark.MarkedByName;
                meter.AuditMarkedAt = mark.MarkedAt;
            }
        foreach (var appointment in report.TomorrowAppointments)
            if (byKey.TryGetValue((ShiftAuditSections.TomorrowAppointments,
                    "appointment:" + appointment.Id), out var mark))
            {
                appointment.AuditMarked = mark.IsMarked;
                appointment.AuditMarkedByName = mark.MarkedByName;
                appointment.AuditMarkedAt = mark.MarkedAt;
            }
        if (byKey.TryGetValue((ShiftAuditSections.TomorrowBookings, "confirmed"),
                out var confirmedMark))
        {
            report.TomorrowBookingsConfirmedAuditMarked = confirmedMark.IsMarked;
            report.TomorrowBookingsConfirmedAuditMarkedByName =
                confirmedMark.MarkedByName;
            report.TomorrowBookingsConfirmedAuditMarkedAt = confirmedMark.MarkedAt;
        }
        if (byKey.TryGetValue((ShiftAuditSections.TomorrowBookings, "unconfirmed"),
                out var unconfirmedMark))
        {
            report.TomorrowBookingsUnconfirmedAuditMarked = unconfirmedMark.IsMarked;
            report.TomorrowBookingsUnconfirmedAuditMarkedByName =
                unconfirmedMark.MarkedByName;
            report.TomorrowBookingsUnconfirmedAuditMarkedAt = unconfirmedMark.MarkedAt;
        }
        if (byKey.TryGetValue((ShiftAuditSections.IdleCustomers, "idle_customers"),
                out var idleMark))
        {
            report.IdleCustomersAuditMarked = idleMark.IsMarked;
            report.IdleCustomersAuditMarkedByName = idleMark.MarkedByName;
            report.IdleCustomersAuditMarkedAt = idleMark.MarkedAt;
        }
    }
}
