using System.Text.Json;
using Ubp.Application.Services;

namespace Ubp.Web.Endpoints;

/// <summary>
/// استقبال أحداث الحضور من الأجهزة — POST /webhooks/attendance (0252).
/// على نمط WhatsAppWebhookEndpoints: مجموعة مجهولة بلا Antiforgery؛ والمصادقة
/// هنا بمفتاح API لكل جهاز في هيدر X-Device-Api-Key (لا يفتح أي Endpoint آخر).
/// الجسم حدث واحد أو مصفوفة (أو { "events": [...] }) بالصيغة الموحدة — انظر
/// التعليق الرأسي في AttendanceIngestModels.cs.
/// </summary>
public static class AttendanceWebhookEndpoints
{
    public const string ApiKeyHeader = "X-Device-Api-Key";

    public static IEndpointRouteBuilder MapAttendanceWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/webhooks/attendance").AllowAnonymous().DisableAntiforgery();
        group.MapPost("/", ReceiveAsync);
        return app;
    }

    public static async Task<IResult> ReceiveAsync(HttpContext context,
        AttendanceIngestService ingest, GenericHttpJsonAttendanceAdapter adapter,
        CancellationToken ct)
    {
        var rawKey = context.Request.Headers[ApiKeyHeader].ToString();
        var device = await ingest.AuthenticateAsync(rawKey, ct);
        if (device is null || !device.IsActive)
            return Results.Json(new { error = "unauthorized", message = "مفتاح جهاز غير صالح." },
                statusCode: StatusCodes.Status401Unauthorized);

        JsonElement payload;
        try
        {
            payload = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "invalid_json", message = "الجسم ليس JSON صالحاً." },
                statusCode: StatusCodes.Status400BadRequest);
        }

        IReadOnlyList<CanonicalAttendanceEvent> events;
        try
        {
            events = adapter.Normalize(payload);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "invalid_payload", message = "الحمولة ليست حدثاً أو قائمة أحداث." },
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (events.Count == 0)
            return Results.Json(new { error = "empty_payload", message = "لا توجد أحداث في الحمولة." },
                statusCode: StatusCodes.Status400BadRequest);

        var response = await ingest.IngestAsync(device, events, ct);
        return Results.Ok(response);
    }
}
