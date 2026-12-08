using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Web.Startup;

namespace Ubp.Web.Endpoints;

/// <summary>
/// واجهة تطبيق العملاء (Android) — 0278. المصادقة برأس <c>X-Customer-Token</c> فقط (رمز جلسة عميل)،
/// منفصلة عن JWT/كوكي الموظفين؛ وكل البيانات مقيّدة بهوية الجلسة لا بأي معرّف يرسله التطبيق.
/// </summary>
public static class CustomerAppEndpoints
{
    public const string TokenHeader = "X-Customer-Token";
    private const string IdentityKey = "customer_app_identity";

    public sealed record LoginRequest(string? Phone, string? Password);
    public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

    public static IEndpointRouteBuilder MapCustomerAppEndpoints(this IEndpointRouteBuilder app)
    {
        var open = app.MapGroup("/api/v1/customer-app").DisableAntiforgery().AllowAnonymous();
        open.MapGet("/config", GetConfig);
        open.MapPost("/login", Login).RequireRateLimiting(RateLimitingRegistration.LoginPolicy);

        var secured = app.MapGroup("/api/v1/customer-app").DisableAntiforgery().AllowAnonymous()
            .AddEndpointFilter(RequireCustomerAsync);
        secured.MapPost("/password", ChangePassword)
            .RequireRateLimiting(RateLimitingRegistration.LoginPolicy);
        secured.MapPost("/logout", Logout);
        secured.MapGet("/home", (HttpContext c, CustomerAppService s, CancellationToken ct) =>
            s.GetHomeAsync(Identity(c), ct));
        secured.MapGet("/packages", (HttpContext c, CustomerAppService s, CancellationToken ct) =>
            s.ListPackagesAsync(Identity(c), ct));
        secured.MapGet("/sessions", (HttpContext c, CustomerAppService s, CancellationToken ct) =>
            s.ListSessionsAsync(Identity(c), ct));
        secured.MapGet("/payments", (HttpContext c, CustomerAppService s, CancellationToken ct) =>
            s.ListPaymentsAsync(Identity(c), ct));
        secured.MapGet("/appointments", (HttpContext c, CustomerAppService s, CancellationToken ct) =>
            s.ListAppointmentsAsync(Identity(c), ct));
        secured.MapCustomerAppStoreEndpoints();
        return app;
    }

    private static async Task<IResult> GetConfig(CustomerAppService service, CancellationToken ct)
    {
        var s = await service.GetPublicSettingsAsync(ct);
        return Results.Ok(new
        {
            enabled = s.Enabled, appName = s.AppName, primaryColor = s.PrimaryColor,
            screens = new
            {
                packages = s.ShowPackages, sessions = s.ShowSessions, payments = s.ShowPayments,
                appointments = s.ShowAppointments, balance = s.ShowBalance,
                booking = s.ShowBooking, shop = s.ShowShop, offers = s.ShowOffers,
                calculator = s.ShowCalculator, referral = s.ShowReferral
            }
        });
    }

    private static async Task<IResult> Login(HttpContext context, LoginRequest request,
        CustomerAppService service, CancellationToken ct)
    {
        var ip = context.Connection.RemoteIpAddress?.ToString();
        var result = await service.LoginAsync(request.Phone, request.Password, ip, ct);
        if (!result.Success)
            return Results.Json(new { error = result.ErrorKey }, statusCode: 401);
        return Results.Ok(new
        {
            token = result.Token, mustChangePassword = result.MustChangePassword, name = result.Name
        });
    }

    private static async Task<IResult> ChangePassword(HttpContext context,
        ChangePasswordRequest request, CustomerAppService service, CancellationToken ct)
    {
        await service.ChangePasswordAsync(Identity(context), request.CurrentPassword,
            request.NewPassword, ct);
        return Results.Ok(new { success = true });
    }

    private static async Task<IResult> Logout(HttpContext context, CustomerAppService service,
        CancellationToken ct)
    {
        await service.LogoutAsync(Identity(context), ct);
        return Results.Ok(new { success = true });
    }

    private static async ValueTask<object?> RequireCustomerAsync(EndpointFilterInvocationContext ctx,
        EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var service = http.RequestServices.GetRequiredService<CustomerAppService>();
        var identity = await service.AuthenticateAsync(http.Request.Headers[TokenHeader].ToString(),
            http.RequestAborted);
        if (identity is null)
            return Results.Json(new { error = "customer_app.unauthorized" }, statusCode: 401);
        http.Items[IdentityKey] = identity;
        return await next(ctx);
    }

    internal static CustomerAppIdentity Identity(HttpContext context) =>
        context.Items[IdentityKey] as CustomerAppIdentity
        ?? throw new InvalidOperationException("Customer identity missing.");
}
