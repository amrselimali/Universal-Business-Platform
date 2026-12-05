using System.Text.Json;

namespace Ubp.Application.Services;

// ===========================================================================
// عقد محولات أجهزة الحضور — 0252.
// ---------------------------------------------------------------------------
// المحول يحوّل حمولة بائع ما (JSON خام) إلى أحداث بالصيغة الموحدة
// (CanonicalAttendanceEvent)؛ وخدمة الاستقبال لا تعرف أي بائع — تتعامل مع
// الأحداث الموحدة فقط. المحول العام أدناه يقبل الصيغة الموحدة نفسها مباشرةً،
// فأي ماكينة تبعث JSON موحداً عبر الإنترنت تعمل بلا محول خاص.
// لإضافة محول خاص ببائع مستقبلاً (بلا أي تعديل في الكود القائم):
//   1) نفّذ IAttendanceDeviceAdapter: حوّل حقول البائع إلى الصيغة الموحدة
//      (كود الموظف لدى الماكينة + الطابع الزمني + الاتجاه + رقم السجل).
//   2) سجّله في DI بمفتاحه (AdapterKey) واربطه بالجهاز من شاشة إدارة الأجهزة
//      (حقل adapter_key مستقبلي على attendance_devices — ليس في هذه النواة).
//   3) لا أسماء بائعين ولا روابط ولا خرائط مكتوبة في الكود — كل خصوصية بائع
//      تبقى داخل ملف محوله وحده.
// ===========================================================================

/// <summary>عقد تحويل حمولة جهاز (JSON خام) إلى أحداث موحدة.</summary>
public interface IAttendanceDeviceAdapter
{
    /// <summary>مفتاح المحول (مثال: "generic-http-json")؛ يُستخدَم لربطه بالجهاز.</summary>
    string AdapterKey { get; }

    /// <summary>حوّل الحمولة الخام إلى أحداث موحدة؛ أخطاء البنية تُرمى JsonException.</summary>
    IReadOnlyList<CanonicalAttendanceEvent> Normalize(JsonElement payload);
}

/// <summary>
/// المحول العام HTTP-JSON: يقبل الصيغة الموحدة نفسها — حدث واحد أو مصفوفة
/// أحداث أو كائن { "events": [...] }. أي ماكينة تبعث بهذه الصيغة تعمل مباشرة.
/// </summary>
public sealed class GenericHttpJsonAttendanceAdapter : IAttendanceDeviceAdapter
{
    public string AdapterKey => "generic-http-json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public IReadOnlyList<CanonicalAttendanceEvent> Normalize(JsonElement payload)
    {
        JsonElement eventsElement = payload;
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("events", out var eventsProp)
            && eventsProp.ValueKind == JsonValueKind.Array)
        {
            eventsElement = eventsProp;
        }

        if (eventsElement.ValueKind == JsonValueKind.Array)
        {
            var list = JsonSerializer.Deserialize<List<CanonicalAttendanceEvent>>(
                eventsElement.GetRawText(), Options);
            return list ?? new List<CanonicalAttendanceEvent>();
        }

        if (eventsElement.ValueKind == JsonValueKind.Object)
        {
            var single = JsonSerializer.Deserialize<CanonicalAttendanceEvent>(
                eventsElement.GetRawText(), Options);
            return single is null
                ? new List<CanonicalAttendanceEvent>()
                : new List<CanonicalAttendanceEvent> { single };
        }

        throw new JsonException("Attendance payload must be a JSON object or array of events.");
    }
}
