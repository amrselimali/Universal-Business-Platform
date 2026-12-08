using Ubp.Application.Contracts;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Endpoints;

/// <summary>
/// واجهة أبلكيشن الموظفين — 0225. الدخول بنفس يوزر الموقع (POST /api/v1/auth/login ثم
/// Authorization: Bearer)، والجلسة تُتحقق بـ SessionValidationMiddleware مثل الموقع تمامًا.
/// </summary>
public static class MobileEndpoints
{
    public static IEndpointRouteBuilder MapMobileEndpoints(this IEndpointRouteBuilder app)
    {
        // لون البرنامج العام من الإعدادات (شاشة الإعدادات العامة) — قبل الدخول، بلا أي بيانات أخرى.
        app.MapGet("/api/v1/mobile/theme", async (ISettingsService settings, CancellationToken ct) =>
        {
            var s = await settings.GetAsync(ct);
            return Results.Ok(new { color = s.ThemeColor });
        }).AllowAnonymous();

        var api = app.MapGroup("/api/v1/mobile").DisableAntiforgery().RequireAuthorization()
            .AddEndpointFilter(TranslateErrorsAsync);

        api.MapGet("/me", async (HttpContext c, MobileAppService s, CancellationToken ct) =>
            Results.Ok(await s.GetProfileAsync(Actor(c), ct)));

        api.MapGet("/reservations", async (HttpContext c, MobileAppService s, string? search,
                string? branches, int? page, bool? openOnly, CancellationToken ct) =>
            Results.Ok(await s.ListReservationsAsync(Actor(c), search, ParseIds(branches),
                page is > 0 ? page.Value : 1, openOnly ?? true, ct)));

        api.MapGet("/reservations/{lineId:guid}/execution", async (Guid lineId, HttpContext c,
                MobileAppService s, CancellationToken ct) =>
            Results.Ok(await s.GetExecutionFormAsync(Actor(c), lineId, ct)));

        api.MapPost("/reservations/{lineId:guid}/execute", async (Guid lineId,
                MobileExecuteRequest request, HttpContext c, MobileAppService s, CancellationToken ct) =>
            Results.Ok(await s.ExecuteAsync(Actor(c), lineId, request, ct)));
        return app;
    }

    /// <summary>أخطاء الأعمال تُرسل للأبلكيشن برسالتها العربية الجاهزة (نفس نصوص الموقع).</summary>
    private static async ValueTask<object?> TranslateErrorsAsync(EndpointFilterInvocationContext ctx,
        EndpointFilterDelegate next)
    {
        try { return await next(ctx); }
        catch (AppException ex)
        {
            var translator = ctx.HttpContext.RequestServices.GetRequiredService<Translator>();
            var message = translator.Get("ar", ex.Code);
            foreach (var (key, value) in ex.Args) message = message.Replace("{" + key + "}", value);
            return Results.Json(new { error = ex.Code, message }, statusCode: ex.StatusCode);
        }
    }

    private static List<Guid> ParseIds(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct().Take(50).ToList();

    /// <summary>سياق الفاعل من الجلسة المتحقق منها — بلا جلسة يُرفض الطلب (401).</summary>
    private static ActorContext Actor(HttpContext context)
    {
        if (context.Items["session"] is not SessionUser session)
            throw new AppException("auth.session_expired", Microsoft.AspNetCore.Http.StatusCodes.Status401Unauthorized);
        return new ActorContext
        {
            UserId = session.User.Id, Username = session.User.Username, Name = session.User.Name,
            IsAdmin = session.User.IsAdmin, IsSuperAdmin = session.User.IsSuperAdmin,
            MustChangePassword = session.MustChangePassword, RequiresShift = session.User.RequiresShift,
            Language = session.UserLanguage, CurrentBranchId = session.BranchId,
            FilterBranchIds = session.FilterBranchIds, AllowedBranchIds = session.BranchIds,
            AllBranchIds = session.AllBranchIds,
            IpAddress = context.Connection.RemoteIpAddress?.ToString(),
            TraceId = context.Items["TraceId"]?.ToString() ?? context.TraceIdentifier
        };
    }
}
