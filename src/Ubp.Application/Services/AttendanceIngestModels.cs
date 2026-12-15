using System.Text.Json.Serialization;

namespace Ubp.Application.Services;

// ===========================================================================
// الصيغة الموحدة لاستقبال أحداث الحضور من أي ماكينة (محايدة للبائع) — 0252.
// ---------------------------------------------------------------------------
// الهيدر:   X-Device-Api-Key: <المفتاح الخام للجهاز> (يُقابَل بهاشه المخزَّن)
// المسار:   POST /webhooks/attendance
// الجسم:    حدث واحد أو مصفوفة أحداث (JSON)، كل حدث:
//   {
//     "device_employee_code": "EMP-101",          // كود الموظف لدى الماكينة (مطلوب)
//     "event_time": "2026-12-05T08:02:00+02:00",  // ISO 8601 بإزاحة (مطلوب)
//     "direction": "in",                          // "in" دخول | "out" خروج (مطلوب)
//     "device_record_no": "98765"                 // رقم سجل الجهاز (اختياري)
//   }
// الرد (200 دائماً بعد نجاح المصادقة):
//   { "results": [ { "device_employee_code": "EMP-101",
//                    "event_time": "2026-12-05T08:02:00+02:00", "direction": "in",
//                    "accepted": true, "reason": "accepted" } ] }
// أسباب الرفض: duplicate | unknown_employee_code | invalid_direction |
//   invalid_timestamp | future_timestamp | missing_field.
// المصادقة الفاشلة (مفتاح خاطئ/جهاز مجهول/موقوف): 401 بلا تفصيل أيّها.
// قاعدة اليومية: work_date = تاريخ event_time في إزاحته المرسَلة؛ وساعات العمل
//   = آخر خروج − أول دخول في اليوم (overtime/absence = 0 حتى تطبَّق قواعد
//   الوردية)، والحالة raw مثل اليدوي وتُعتمَد من شاشة الحضور القائمة.
// متطلب تشغيل: السيرفر يحتاج رابطاً عاماً على الإنترنت ليصل إليه دفع الماكينات.
// ===========================================================================

/// <summary>حدث حضور واحد بالصيغة الموحدة.</summary>
public sealed class CanonicalAttendanceEvent
{
    [JsonPropertyName("device_employee_code")]
    public string DeviceEmployeeCode { get; set; } = "";

    /// <summary>الطابع الزمني كما أرسلته الماكينة (بإزاحته)؛ يُحفَظ timestamptz.</summary>
    [JsonPropertyName("event_time")]
    public DateTimeOffset? EventTime { get; set; }

    /// <summary>in | out.</summary>
    [JsonPropertyName("direction")]
    public string Direction { get; set; } = "";

    [JsonPropertyName("device_record_no")]
    public string? DeviceRecordNo { get; set; }
}

/// <summary>نتيجة حدث واحد في الرد.</summary>
public sealed class AttendanceIngestResultItem
{
    [JsonPropertyName("device_employee_code")]
    public string DeviceEmployeeCode { get; set; } = "";

    [JsonPropertyName("event_time")]
    public string? EventTime { get; set; }

    [JsonPropertyName("direction")]
    public string Direction { get; set; } = "";

    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; }

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";
}

/// <summary>رد الاستقبال: نتيجة مستقلة لكل حدث (لا تفشل الدفعة كلها بخطأ حدث).</summary>
public sealed class AttendanceIngestResponse
{
    [JsonPropertyName("results")]
    public List<AttendanceIngestResultItem> Results { get; set; } = new();
    /// <summary>دفعة الاستيراد القابلة للإلغاء (0292) لاستيراد الملف.</summary>
    [JsonPropertyName("import_batch_id")]
    public Guid? ImportBatchId { get; set; }
}

/// <summary>أسباب الرفض/القبول الموحدة (تُخزَّن في attendance_ingest_log.reason).</summary>
public static class AttendanceIngestReasons
{
    public const string Accepted = "accepted";
    public const string Duplicate = "duplicate";
    public const string UnknownEmployeeCode = "unknown_employee_code";
    public const string InvalidDirection = "invalid_direction";
    public const string InvalidTimestamp = "invalid_timestamp";
    public const string FutureTimestamp = "future_timestamp";
    public const string MissingField = "missing_field";
    /// <summary>يوم معتمد أو داخل دورة معتمدة: الحدث مرفوض واليومية لا تتغير (0292).</summary>
    public const string AttendanceDayLocked = "attendance_day_locked";
    /// <summary>قُبل الحدث وأُعيد يوم معالَج إلى خام لأن ساعاته تغيرت (0292).</summary>
    public const string AcceptedDayReopened = "accepted_day_reopened";
}
