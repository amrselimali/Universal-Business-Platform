using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>تنفيذ استيراد الملف كدفعة قابلة للإلغاء (0292).</summary>
public sealed partial class AttendanceFileImportService
{
    /// <summary>
    /// ينفّذ معاينة نظيفة فقط كدفعة استيراد قابلة للإلغاء (0292)، بصلاحية
    /// إنشاء/تعديل شاشة الحضور وتدقيق. الأحداث على أيام معتمدة/مقفولة
    /// تُرفض بسبب صريح في النتيجة، والمعالَجة تعود خاماً إن تغيرت ساعاتها.
    /// </summary>
    public async Task<AttendanceIngestResponse> ExecuteAsync(AttendanceDevice device,
        AttendanceFileImportPreview preview, ActorContext? actor = null,
        CancellationToken ct = default)
    {
        if (preview.HasErrors)
            throw new InvalidOperationException("لا يمكن التنفيذ: المعاينة فيها أخطاء — صحّح الملف والربط أولاً.");
        if (preview.ValidEvents.Count == 0)
            throw new InvalidOperationException("لا توجد صفوف صالحة للتنفيذ.");
        if (actor is not null
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollAttendance, ActionCodes.Create, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollAttendance, ActionCodes.Edit, ct))
            throw new Ubp.Core.Results.ForbiddenException();
        var batch = new AttendanceImportBatch
        {
            Id = Guid.NewGuid(), DeviceId = device.Id, Source = "file",
            FileName = preview.FileName
        };
        await _devices.CreateImportBatchAsync(batch, actor?.UserId, ct);
        var response = await _ingest.IngestAsync(device, preview.ValidEvents, ct, batch.Id);
        var accepted = response.Results.Count(r => r.Accepted);
        await _devices.FinishImportBatchAsync(batch.Id, accepted,
            response.Results.Count - accepted, ct);
        response.ImportBatchId = batch.Id;
        if (actor is not null)
            await _audit.WriteAsync(actor, "attendance_import_batches", batch.Id.ToString(),
                "INSERT", null, new { device.Code, preview.FileName, accepted,
                    rejected = response.Results.Count - accepted }, ct);
        return response;
    }

}
