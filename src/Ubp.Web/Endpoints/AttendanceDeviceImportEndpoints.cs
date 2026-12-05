using Ubp.Application.Contracts;
using Ubp.Application.Services;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Endpoints;

/// <summary>
/// تنزيل قالب ملف استيراد الحضور (0255): GET /api/v1/payroll/attendance-devices/import-template.
/// الصلاحية: عرض شاشة الأجهزة؛ الملف XLSX مولَّد بالكاتب اليدوي القائم.
/// </summary>
public static class AttendanceDeviceImportEndpoints
{
    public static IEndpointRouteBuilder MapAttendanceDeviceImportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/payroll/attendance-devices/import-template", async (
            HttpContext context, PermissionService permissions, CancellationToken ct) =>
        {
            var actor = context.Items["session"] is SessionUser session
                ? new ActorContext
                {
                    UserId = session.User.Id,
                    Username = session.User.Username,
                    Name = session.User.Name,
                    IsAdmin = session.User.IsAdmin,
                    IsSuperAdmin = session.User.IsSuperAdmin,
                    MustChangePassword = session.MustChangePassword,
                    RequiresShift = session.User.RequiresShift,
                    Language = session.UserLanguage,
                    CurrentBranchId = session.BranchId,
                    FilterBranchIds = session.FilterBranchIds,
                    AllowedBranchIds = session.BranchIds,
                    AllBranchIds = session.AllBranchIds,
                    IpAddress = context.Connection.RemoteIpAddress?.ToString(),
                    TraceId = context.Items["TraceId"]?.ToString() ?? context.TraceIdentifier
                }
                : null;
            if (actor is null) return Results.Unauthorized();
            if (!await permissions.HasAsync(actor, ScreenCodes.PayrollAttendanceDevices, ActionCodes.View, ct))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var bytes = await AttendanceFileImportService.BuildTemplateAsync(ct);
            return Results.File(bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "attendance-import-template.xlsx");
        }).RequireAuthorization();

        return app;
    }
}
