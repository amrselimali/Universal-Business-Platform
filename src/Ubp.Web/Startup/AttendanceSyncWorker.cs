using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Ubp.Application.Services;

namespace Ubp.Web.Startup;

/// <summary>
/// عامل مزامنة أجهزة الحضور (0255): كل دقيقة يفحص الأجهزة المفعّلة التي حان
/// موعدها (آخر مزامنة أقدم من الفترة المضبوطة لكل جهاز من الشاشة) ويسحبها.
/// الإعدادات من قاعدة البيانات لا من الكود؛ وأي فشل يُسجَّل في سجل المزامنة
/// ولا يوقف العامل. على نمط ShiftAutoCloseWorker (حلقة + Task.Delay).
/// </summary>
public sealed class AttendanceSyncWorker : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<AttendanceSyncWorker> _logger;

    public AttendanceSyncWorker(IServiceScopeFactory scopes, ILogger<AttendanceSyncWorker> logger)
    {
        _scopes = scopes; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var results = await SyncDueAsync(stoppingToken);
                foreach (var result in results.Where(r => r.Success && r.Accepted > 0))
                    _logger.LogInformation("Attendance sync for {DeviceId}: {Accepted} accepted, {Rejected} rejected",
                        result.DeviceId, result.Accepted, result.Rejected);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Attendance sync failed");
            }

            try { await Task.Delay(Poll, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>دورة واحدة؛ عامّة حتى تختبرها الاختبارات دون تشغيل الخدمة.</summary>
    public async Task<IReadOnlyList<AttendanceSyncResult>> SyncDueAsync(CancellationToken ct = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var sync = scope.ServiceProvider.GetRequiredService<AttendanceSyncService>();
        return await sync.SyncDueDevicesAsync(ct);
    }
}
