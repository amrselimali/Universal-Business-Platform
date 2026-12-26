using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// علامات Audit على صفوف تقرير الشفت المغلق تحت المراجعة — 0317.
/// صلاحية منفصلة Audit على شاشة الشفتات، تُتحقق في السيرفر لا الواجهة فقط،
/// والحفظ فوري ويمكن الإلغاء قبل اعتماد المراجعة، وبعده تُقفل العلامات.
/// لا أثر للعلامة على أي حساب أو على اعتماد الشفت.
/// </summary>
public sealed partial class TreasuryService
{
    /// <summary>حفظ/إلغاء علامة Audit لصف واحد بهويته الثابتة داخل الشفت.</summary>
    public async Task<ShiftAuditMark> SetShiftAuditMarkAsync(ActorContext actor, Guid shiftId,
        string section, string rowKey, bool isMarked, CancellationToken ct = default)
    {
        // HasAsync لا RequireAsync: علامة Audit تُسجَّل والشفت مغلق تحت المراجعة،
        // فلا تخضع لبوابة «لازم شفت مفتوح» الخاصة بالتسجيلات التشغيلية.
        if (!await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Audit, ct))
            throw new ForbiddenException();

        var shift = await _treasury.GetShiftAsync(shiftId, ct)
            ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, shift.BranchId);

        // الهوية يجب أن تكون صفاً معروضاً فعلاً في هذا القسم من تقرير هذا الشفت،
        // حتى لا تُحفظ علامة على مفتاح مخترع أو صف من قسم آخر.
        var report = await _treasury.GetShiftReportAsync(shiftId, ct);
        var known = section switch
        {
            ShiftAuditSections.Collections =>
                report.Lines.Any(l => l.AuditKey == rowKey),
            ShiftAuditSections.Expenses =>
                report.Expenses.Any(e => e.AuditKey == rowKey),
            ShiftAuditSections.CashCounts =>
                report.CashCounts.Any(c => "treasury:" + c.TreasuryId == rowKey),
            ShiftAuditSections.Meters =>
                report.Meters.Any(m => "meter:" + m.AssetId == rowKey),
            ShiftAuditSections.TomorrowAppointments =>
                report.TomorrowAppointments.Any(a => "appointment:" + a.Id == rowKey),
            // سطرا حجوزات اليوم التالي وسطر العملاء الخاملين معروضة دائماً
            // في التقرير، فهويتها ثابتة بلا صف مصدر.
            ShiftAuditSections.TomorrowBookings =>
                rowKey is "confirmed" or "unconfirmed",
            ShiftAuditSections.IdleCustomers => rowKey == "idle_customers",
            _ => false
        };
        if (!known)
            throw new ValidationAppException("validation.shift_audit_row_unknown");

        var mark = await _treasury.SetShiftAuditMarkAsync(shiftId, section, rowKey,
            isMarked, actor.UserId, ct);
        await _audit.WriteAsync(actor, "shift_audit_marks", shiftId.ToString(), "UPDATE",
            new { section, row_key = rowKey, is_marked = !isMarked },
            new { section, row_key = rowKey, is_marked = isMarked }, ct);
        return mark;
    }

    /// <summary>
    /// علامات Audit لا تُرسل أصلاً في بيانات التقرير إلا لمن يملك صلاحيتها
    /// وفي أي شفت مغلق فعلياً — تحت المراجعة أو معتمدها أو بقيمة مراجعة
    /// قديمة (none). الشفت المفتوح — ومنه المعاد فتحه — لا تصله علامة ولا
    /// مفتاح ولا CanAudit، فلا يظهر فيه مربع ولا تلميح مراجعة بأي صورة.
    /// </summary>
    private async Task ApplyAuditVisibilityAsync(ActorContext actor, ShiftReport report,
        CancellationToken ct)
    {
        var auditVisible = ShiftReviewStatuses.IsAuditVisible(
            report.Shift.Status, report.Shift.ReviewStatus);
        report.CanAudit = auditVisible &&
            await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Audit, ct);
        if (report.CanAudit) return;
        foreach (var line in report.Lines)
        {
            line.AuditKey = null;
            line.AuditMarked = false;
            line.AuditMarkedByName = null;
            line.AuditMarkedAt = null;
        }
        foreach (var expense in report.Expenses)
        {
            expense.AuditKey = null;
            expense.AuditMarked = false;
            expense.AuditMarkedByName = null;
            expense.AuditMarkedAt = null;
        }
        foreach (var count in report.CashCounts)
        {
            count.AuditMarked = false;
            count.AuditMarkedByName = null;
            count.AuditMarkedAt = null;
        }
        foreach (var meter in report.Meters)
        {
            meter.AuditMarked = false;
            meter.AuditMarkedByName = null;
            meter.AuditMarkedAt = null;
        }
        foreach (var appointment in report.TomorrowAppointments)
        {
            appointment.AuditMarked = false;
            appointment.AuditMarkedByName = null;
            appointment.AuditMarkedAt = null;
        }
        report.TomorrowBookingsConfirmedAuditMarked = false;
        report.TomorrowBookingsConfirmedAuditMarkedByName = null;
        report.TomorrowBookingsConfirmedAuditMarkedAt = null;
        report.TomorrowBookingsUnconfirmedAuditMarked = false;
        report.TomorrowBookingsUnconfirmedAuditMarkedByName = null;
        report.TomorrowBookingsUnconfirmedAuditMarkedAt = null;
        report.IdleCustomersAuditMarked = false;
        report.IdleCustomersAuditMarkedByName = null;
        report.IdleCustomersAuditMarkedAt = null;
    }
}
