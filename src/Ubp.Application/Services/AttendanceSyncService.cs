using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

// ===========================================================================
// مزامنة سحب الحضور عبر الإنترنت (0255) — الطريقة الثانية.
// ---------------------------------------------------------------------------
// السحب يمر عبر المحول المسجل بمفتاحه ثم عبر نفس خدمة الاستقبال
// (AttendanceIngestService) — نفس منع التكرار ونفس سجل الاستقبال ونفس
// اليوميات raw. لا يلمس الدفع ولا محرك الحساب.
// فرض "إنترنت فقط": الرابط يُتحقَّق عند الحفظ وقبل كل سحب — يُرفَض أي رابط
// يشير لعنوان خاص/محلي (RFC1918/localhost/loopback/link-local). التحقق يشمل
// العنوان الحرفي وحلّ DNS للاسم (أي عنوان محلول خاص يرفض الرابط كله).
// الاعتماد الصادر يُخزَّن كما هو (نصاً) على سابقة توكن واتساب
// (branch_whatsapp_settings.access_token): سرٌّ يجب إرساله كما هو عند كل
// سحب، فتجزئته أحادية الاتجاه تجعله غير قابل للاستخدام.
// ===========================================================================

/// <summary>مدقق روابط المزامنة — إنترنت فقط (بلا LAN).</summary>
public static class AttendanceSyncUrlValidator
{
    /// <summary>يفحص الرابط؛ يرمي ArgumentException برسالة عربية عند الرفض.</summary>
    public static async Task ValidateAsync(string? url, bool allowPrivateHosts = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("رابط المزامنة مطلوب.");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("رابط المزامنة يجب أن يبدأ بـ http:// أو https://.");

        var host = uri.Host;
        // allowPrivateHosts: ممر اختبار فقط (هارنس محلي) — مسار الإنتاج يستدعي
        // دائماً بالقيمة الافتراضية false فيرفض أي مضيف خاص/محلي.
        if (allowPrivateHosts) return;
        if (IsLocalHostName(host))
            RejectPrivate(host);
        if (IPAddress.TryParse(host, out var literal))
        {
            if (IsPrivateOrReserved(literal)) RejectPrivate(host);
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"تعذّر حلّ اسم مضيف رابط المزامنة ({host}): {ex.Message}");
        }
        if (addresses.Length == 0)
            throw new ArgumentException($"تعذّر حلّ اسم مضيف رابط المزامنة ({host}).");
        foreach (var address in addresses)
        {
            if (IsPrivateOrReserved(address)) RejectPrivate(host);
        }
    }

    private static void RejectPrivate(string host) =>
        throw new ArgumentException(
            $"رابط المزامنة يشير إلى عنوان محلي/خاص ({host}) — المزامنة عبر الإنترنت فقط، بلا شبكة محلية.");

    private static bool IsLocalHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".home", StringComparison.OrdinalIgnoreCase);

    /// <summary>خاص/محجوز: loopback وRFC1918 وlink-local وunique-local وCGNAT.</summary>
    public static bool IsPrivateOrReserved(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return true;
            var bytes = address.GetAddressBytes();
            // fc00::/7 unique-local
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            return false;
        }
        var b = address.GetAddressBytes();
        if (b[0] == 10) return true;                                    // 10/8
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;        // 172.16/12
        if (b[0] == 192 && b[1] == 168) return true;                    // 192.168/16
        if (b[0] == 169 && b[1] == 254) return true;                    // 169.254/16
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;      // 100.64/10 CGNAT
        if (b[0] == 127) return true;                                   // 127/8
        if (b[0] == 0) return true;                                     // 0/8
        return false;
    }
}

/// <summary>نتيجة مزامنة جهاز واحد.</summary>
public sealed class AttendanceSyncResult
{
    public Guid DeviceId { get; set; }
    public bool Success { get; set; }
    public int Accepted { get; set; }
    public int Rejected { get; set; }
    public string? Message { get; set; }
}

/// <summary>مزامنة سحب الحضور من رابط قابل للضبط لكل جهاز.</summary>
public sealed class AttendanceSyncService
{
    public const string HttpClientName = "attendance-sync";
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    public const int MaxPayloadBytes = 5_000_000;

    private readonly IAttendanceDeviceRepository _devices;
    private readonly AttendanceIngestService _ingest;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IReadOnlyList<IAttendanceDeviceAdapter> _adapters;
    private readonly bool _allowPrivateHosts;

    public AttendanceSyncService(IAttendanceDeviceRepository devices,
        AttendanceIngestService ingest, IHttpClientFactory httpFactory,
        IEnumerable<IAttendanceDeviceAdapter> adapters, bool allowPrivateHosts = false)
    {
        _devices = devices;
        _ingest = ingest;
        _httpFactory = httpFactory;
        _adapters = adapters.ToList();
        _allowPrivateHosts = allowPrivateHosts;
    }

    /// <summary>يحفظ إعدادات المزامنة بعد التحقق (رابط إنترنت فقط + فترة 5–1440).</summary>
    public async Task SaveSettingsAsync(AttendanceDeviceSyncSettings settings, Guid? updatedBy,
        CancellationToken ct = default)
    {
        await AttendanceSyncUrlValidator.ValidateAsync(settings.SyncUrl, _allowPrivateHosts, ct);
        if (settings.IntervalMinutes is < 5 or > 1440)
            throw new ArgumentException("فترة المزامنة يجب أن تكون بين 5 و1440 دقيقة.");
        if (settings.AuthKind is not ("none" or "bearer" or "basic" or "header"))
            throw new ArgumentException("نوع الاعتماد غير معروف.");
        if (settings.AuthKind != "none" && string.IsNullOrWhiteSpace(settings.AuthSecret))
            throw new ArgumentException("الاعتماد يتطلب إدخال السر.");
        if (string.IsNullOrWhiteSpace(settings.AdapterKey))
            settings.AdapterKey = "generic-http-json";
        if (settings.Id == Guid.Empty) settings.Id = Guid.NewGuid();
        await _devices.UpsertSyncSettingsAsync(settings, updatedBy, ct);
    }

    /// <summary>مزامنة جهاز واحد عند الطلب (زر "مزامنة الآن") — يسجّل تشغيلاً دائماً.</summary>
    public async Task<AttendanceSyncResult> SyncDeviceAsync(Guid deviceId, string triggeredBy,
        CancellationToken ct = default)
    {
        var runId = await _devices.InsertSyncRunAsync(new AttendanceSyncRun
        {
            Id = Guid.NewGuid(),
            DeviceId = deviceId,
            TriggeredBy = triggeredBy,
            Status = "failed",
            Message = "بدأت المزامنة."
        }, ct);
        var result = await SyncDeviceCoreAsync(deviceId, ct);
        await _devices.FinishSyncRunAsync(runId,
            result.Success ? "ok" : "failed", result.Message, result.Accepted, result.Rejected, ct);
        await _devices.UpdateSyncSettingsLastRunAsync(deviceId,
            result.Success ? "ok" : "failed", result.Message, result.Accepted, result.Rejected, ct);
        return result;
    }

    /// <summary>مزامنة كل الأجهزة المفعّلة التي حان موعدها (للعامل الخلفي).</summary>
    public async Task<IReadOnlyList<AttendanceSyncResult>> SyncDueDevicesAsync(
        CancellationToken ct = default)
    {
        var results = new List<AttendanceSyncResult>();
        var now = DateTimeOffset.UtcNow;
        foreach (var settings in await _devices.ListEnabledSyncSettingsAsync(ct))
        {
            if (settings.LastSyncAt is not null
                && now - settings.LastSyncAt.Value < TimeSpan.FromMinutes(settings.IntervalMinutes))
                continue;
            results.Add(await SyncDeviceAsync(settings.DeviceId, "scheduled", ct));
        }
        return results;
    }

    private async Task<AttendanceSyncResult> SyncDeviceCoreAsync(Guid deviceId, CancellationToken ct)
    {
        var result = new AttendanceSyncResult { DeviceId = deviceId };
        var device = await _devices.GetDeviceAsync(deviceId, ct);
        if (device is null)
        {
            result.Message = "الجهاز غير موجود.";
            return result;
        }
        if (!device.IsActive)
        {
            result.Message = "الجهاز موقوف — فعّله أولاً.";
            return result;
        }
        var settings = await _devices.GetSyncSettingsAsync(deviceId, ct);
        if (settings is null || !settings.IsEnabled)
        {
            result.Message = "المزامنة غير مفعّلة لهذا الجهاز.";
            return result;
        }

        string body;
        try
        {
            // إعادة التحقق قبل كل سحب: DNS قد يتغير بعد الحفظ.
            await AttendanceSyncUrlValidator.ValidateAsync(settings.SyncUrl, _allowPrivateHosts, ct);
            using var client = _httpFactory.CreateClient(HttpClientName);
            client.Timeout = RequestTimeout;
            using var request = new HttpRequestMessage(HttpMethod.Get, settings.SyncUrl);
            ApplyAuth(request, settings);
            using var httpResponse = await client.SendAsync(request, ct);
            if (!httpResponse.IsSuccessStatusCode)
            {
                result.Message = $"رابط المزامنة ردّ {(int)httpResponse.StatusCode} — لم يُستورَد شيء.";
                return result;
            }
            var bytes = await httpResponse.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > MaxPayloadBytes)
            {
                result.Message = "حمولة المزامنة أكبر من الحد المسموح (5MB) — لم يُستورَد شيء.";
                return result;
            }
            body = System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (ArgumentException ex)
        {
            result.Message = ex.Message;
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            result.Message = $"تعذّر الوصول لرابط المزامنة: {ex.Message} — لم يُستورَد شيء.";
            return result;
        }

        JsonElement payload;
        try
        {
            payload = JsonSerializer.Deserialize<JsonElement>(body);
        }
        catch (JsonException)
        {
            result.Message = "ردّ المزامنة ليس JSON صالحاً — لم يُستورَد شيء.";
            return result;
        }

        var adapter = _adapters.FirstOrDefault(a =>
            a.AdapterKey.Equals(settings.AdapterKey, StringComparison.OrdinalIgnoreCase));
        if (adapter is null)
        {
            result.Message = $"المحول '{settings.AdapterKey}' غير مسجَّل — لم يُستورَد شيء.";
            return result;
        }

        IReadOnlyList<CanonicalAttendanceEvent> events;
        try
        {
            events = adapter.Normalize(payload);
        }
        catch (JsonException)
        {
            result.Message = "حمولة المزامنة ليست حدثاً أو قائمة أحداث — لم يُستورَد شيء.";
            return result;
        }

        var response = await _ingest.IngestAsync(device, events, ct);
        result.Accepted = response.Results.Count(r => r.Accepted);
        result.Rejected = response.Results.Count - result.Accepted;
        result.Success = true;
        result.Message = events.Count == 0
            ? "لا توجد أحداث جديدة في رابط المزامنة."
            : $"تمت المزامنة: مقبول {result.Accepted}، مرفوض {result.Rejected}.";
        return result;
    }

    private static void ApplyAuth(HttpRequestMessage request, AttendanceDeviceSyncSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.AuthSecret)) return;
        var secret = settings.AuthSecret.Trim();
        switch (settings.AuthKind)
        {
            case "bearer":
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
                break;
            case "basic":
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)));
                break;
            case "header":
                var name = string.IsNullOrWhiteSpace(settings.AuthHeaderName)
                    ? "Authorization" : settings.AuthHeaderName.Trim();
                request.Headers.TryAddWithoutValidation(name, secret);
                break;
        }
    }
}
