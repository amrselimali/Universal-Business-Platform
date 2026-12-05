using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>جزء من AttendanceSyncService — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class AttendanceSyncService
{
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
