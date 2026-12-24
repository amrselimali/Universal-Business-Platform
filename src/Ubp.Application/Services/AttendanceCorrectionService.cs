using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تصحيحات الحضور والبصمة (0292): إلغاء دفعة استيراد، حذف بصمة/يوم، تعديل
/// يوم أو فترة، تراجع عن الاعتماد — كلها بصلاحية وسبب وتدقيق، وممنوعة على
/// يوم معتمد (حذف/تعديل) أو داخل دورة مرتبات معتمدة/مرحّلة (الكل)، ما عدا
/// إلغاء دفعة الاستيراد: يفرّغ يومياتها حتى لو معتمدة، ويمنعه فقط كون اليوم
/// داخل دورة مرتبات معتمدة/مرحّلة.
/// </summary>
public sealed class AttendanceCorrectionService
{
    private readonly IAttendanceDeviceRepository _devices;
    private readonly IPayrollOperationsRepository _operations;
    private readonly AttendanceIngestService _ingest;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public AttendanceCorrectionService(IAttendanceDeviceRepository devices,
        IPayrollOperationsRepository operations, AttendanceIngestService ingest,
        PermissionService permissions, AuditService audit)
    {
        _devices = devices;
        _operations = operations;
        _ingest = ingest;
        _permissions = permissions;
        _audit = audit;
    }

    private Task RequireAsync(ActorContext actor, string action, CancellationToken ct) =>
        _permissions.RequireAsync(actor, ScreenCodes.PayrollAttendance, action, ct: ct);

    private static string RequireReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? throw new ValidationAppException("validation.attendance_reason_required")
            : reason.Trim();

    private async Task<PayrollAttendanceDaily?> DayAsync(Guid employeeId, DateOnly date,
        CancellationToken ct) =>
        (await _operations.ListAttendanceAsync(date, date, employeeId, ct)).SingleOrDefault();

    /// <summary>يمنع التصحيح على يوم داخل دورة معتمدة، وعلى المعتمد إن طُلب.</summary>
    private async Task EnsureCorrectableAsync(Guid employeeId, DateOnly date,
        bool blockApproved, CancellationToken ct)
    {
        if (await _operations.IsAttendanceLockedByPayrollAsync(employeeId, date, ct))
            throw new ValidationAppException("validation.attendance_day_in_approved_run");
        if (blockApproved && (await DayAsync(employeeId, date, ct))?.Status == "approved")
            throw new ValidationAppException("validation.attendance_day_approved");
    }

    /// <summary>دفعات الاستيراد الأخيرة لجهاز (أو كل الأجهزة).</summary>
    public async Task<IReadOnlyList<AttendanceImportBatch>> ListBatchesAsync(
        ActorContext actor, Guid? deviceId, CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.View, ct);
        return await _devices.ListRecentImportBatchesAsync(deviceId, 20, ct);
    }

    /// <summary>
    /// إلغاء دفعة استيراد كاملة وتفريغ يومياتها حتى لو معتمدة: اليوم الذي لم
    /// يبقَ له بصمة مقبولة بعد الإلغاء تُحذف يوميته كلها، والذي بقيت له بصمات
    /// من مصدر آخر يُعاد حسابه منها فقط. يمنع الإلغاءَ فقط كون أي يوم من أيام
    /// الدفعة داخل دورة مرتبات معتمدة/مرحّلة.
    /// </summary>
    public async Task<int> CancelBatchAsync(Guid batchId, string? reason, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.Delete, ct);
        var text = RequireReason(reason);
        var batch = await _devices.GetImportBatchAsync(batchId, ct)
            ?? throw new ValidationAppException("validation.not_found");
        if (batch.Status != "active")
            throw new ValidationAppException("validation.attendance_batch_already_cancelled");
        var days = await _devices.ListBatchAffectedDaysAsync(batchId, ct);
        foreach (var (employeeId, date) in days)
            await EnsureCorrectableAsync(employeeId, date, blockApproved: false, ct);
        var cancelled = await _devices.CancelImportBatchAsync(batchId, actor.UserId, text, ct);
        foreach (var (employeeId, date) in days)
            await RecomputeOrDeleteAsync(employeeId, date, clearJournal: true, ct);
        await _audit.WriteAsync(actor, "attendance_import_batches", batchId.ToString(),
            "DELETE", batch, new { reason = text, cancelledEvents = cancelled, days = days.Count }, ct);
        return cancelled;
    }

    /// <summary>بصمات موظف في يوم لعرضها قبل حذف واحدة.</summary>
    public async Task<IReadOnlyList<AttendanceIngestLogRow>> ListDayPunchesAsync(
        Guid employeeId, DateOnly date, ActorContext actor, CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.View, ct);
        return await _devices.ListDayPunchesAsync(employeeId, date, ct);
    }

    /// <summary>حذف بصمة واحدة وإعادة حساب يومها.</summary>
    public async Task DeletePunchAsync(Guid punchId, Guid employeeId, DateOnly date,
        string? reason, ActorContext actor, CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.Delete, ct);
        var text = RequireReason(reason);
        await EnsureCorrectableAsync(employeeId, date, blockApproved: true, ct);
        var punch = await _devices.CancelPunchAsync(punchId, actor.UserId, text, ct)
            ?? throw new ValidationAppException("validation.not_found");
        await RecomputeOrDeleteAsync(employeeId, date, ct: ct);
        await _audit.WriteAsync(actor, "attendance_ingest_log", punchId.ToString(),
            "DELETE", punch, new { reason = text }, ct);
    }

    /// <summary>حذف يوم حضور كاملاً مع إلغاء بصماته حتى لا يعيده استيراد.</summary>
    public async Task DeleteDayAsync(Guid employeeId, DateOnly date, string? reason,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.Delete, ct);
        var text = RequireReason(reason);
        await EnsureCorrectableAsync(employeeId, date, blockApproved: true, ct);
        var before = await DayAsync(employeeId, date, ct);
        var punches = await _devices.CancelDayPunchesAsync(employeeId, date, actor.UserId, text, ct);
        await _operations.DeleteAttendanceDayAsync(employeeId, date, ct);
        await _audit.WriteAsync(actor, "attendance_daily", employeeId.ToString(),
            "DELETE", before, new { date, reason = text, cancelledPunches = punches }, ct);
    }

    /// <summary>تعديل وقتي يوم واحد؛ الساعات تُحسب والحالة processed.</summary>
    public Task EditDayAsync(Guid employeeId, DateOnly date, TimeOnly checkIn, TimeOnly checkOut,
        ActorContext actor, CancellationToken ct = default) =>
        EditRangeAsync(employeeId, date, date, checkIn, checkOut, actor, ct);

    /// <summary>تطبيق وقتين على أيام موظف في فترة (إنشاء/تحديث كل يوم).</summary>
    public async Task<int> EditRangeAsync(Guid employeeId, DateOnly from, DateOnly to,
        TimeOnly checkIn, TimeOnly checkOut, ActorContext actor, CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.Edit, ct);
        if (to < from || to.DayNumber - from.DayNumber > 366)
            throw new ValidationAppException("validation.attendance_range_invalid");
        var worked = PayrollAttendanceHours.FromTimes(checkIn, checkOut)
            ?? throw new ValidationAppException("validation.attendance_times_required");
        var existing = (await _operations.ListAttendanceAsync(from, to, employeeId, ct))
            .ToDictionary(d => d.WorkDate);
        for (var date = from; date <= to; date = date.AddDays(1))
            await EnsureCorrectableAsync(employeeId, date, blockApproved: true, ct);
        var count = 0;
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            existing.TryGetValue(date, out var day);
            await _operations.UpsertAttendanceAsync(new PayrollAttendanceDaily
            {
                Id = day?.Id ?? Guid.NewGuid(), EmployeeId = employeeId, WorkDate = date,
                WorkedHours = worked, OvertimeHours = day?.OvertimeHours ?? 0,
                AbsenceHours = day?.AbsenceHours ?? 0, LateHours = day?.LateHours ?? 0,
                WeekendOvertimeHours = day?.WeekendOvertimeHours ?? 0,
                WeekendOvertimeMultiplier = day?.WeekendOvertimeMultiplier ?? 1m,
                CheckIn = checkIn, CheckOut = checkOut, Status = "processed"
            }, ct);
            count++;
        }
        await _audit.WriteAsync(actor, "attendance_daily", employeeId.ToString(), "UPDATE",
            null, new { from, to, checkIn = checkIn.ToString("HH:mm"),
                checkOut = checkOut.ToString("HH:mm"), worked, days = count }, ct);
        return count;
    }

    /// <summary>
    /// تراجع عن اعتماد يوميات فترة: مجموعة موظفين فارغة = الكل في الفرع/الفترة،
    /// وموظف واحد = هو فقط — بنفس فلترة العرض المعروضة.
    /// </summary>
    public async Task<int> UnapproveAsync(DateOnly from, DateOnly to,
        IReadOnlyCollection<Guid>? employeeIds,
        string? reason, ActorContext actor, Guid? branchId = null, CancellationToken ct = default)
    {
        await RequireAsync(actor, ActionCodes.Approve, ct);
        var text = RequireReason(reason);
        var ids = employeeIds?.ToArray() ?? Array.Empty<Guid>();
        // فحص قفل الدورة على النطاق المعروض فقط (فرع/موظفون): يوم معتمد خارج
        // الفرع المعروض داخل دورة معتمدة لا يمنع تراجع اعتماد الفترة المعروضة.
        var approved = (await _operations.ListAttendanceDaysAsync(from, to, branchId, ids, ct))
            .Where(d => d.Status == "approved")
            .Select(d => (d.EmployeeId, d.WorkDate)).ToList();
        foreach (var (employeeId, workDate) in approved)
            await EnsureCorrectableAsync(employeeId, workDate,
                blockApproved: false, ct);
        var count = await _operations.UnapproveAttendanceAsync(from, to, ids, branchId, ct);
        await _audit.WriteAsync(actor, "attendance_daily",
            ids.Length == 1 ? ids[0].ToString() : "period", "UPDATE", null,
            new { from, to, reason = text, unapproved = count }, ct);
        return count;
    }

    /// <summary>
    /// بعد إلغاء بصمات: إعادة حساب، وحذف الصف إن لم يبقَ له مصدر. وإلغاء
    /// الدفعة يفرّغ يومياتها كلها (clearJournal): اليوم بلا بصمة مقبولة
    /// متبقية تُحذف يوميته مهما كانت حالته أو إضافيه/غيابه، فلا تبقى
    /// بقايا الدفعة الملغاة معروضة — حتى لو كانت اليومية معتمدة. والذي بقيت
    /// له بصمات يُعاد حسابه منها فقط متجاوزاً الاعتماد/الوقتين اليدويين،
    /// فيعود خاماً إن تغيّر عن المعتمد حتى يُراجَع ويُعاد اعتماده.
    /// </summary>
    private async Task RecomputeOrDeleteAsync(Guid employeeId, DateOnly date,
        bool clearJournal = false, CancellationToken ct = default)
    {
        var remaining = await _devices.ListDayPunchesAsync(employeeId, date, ct);
        var day = await DayAsync(employeeId, date, ct);
        if (remaining.Count == 0 && day is not null
            && (clearJournal
                || (day.Status == "raw" && day.OvertimeHours == 0
                    && day.AbsenceHours == 0 && day.WeekendOvertimeHours == 0)))
        {
            await _operations.DeleteAttendanceDayAsync(employeeId, date, ct);
            return;
        }
        if (day is not null)
            await _ingest.RecomputeDailyAsync(employeeId, date, ct,
                clearingBatchJournal: clearJournal);
    }
}
