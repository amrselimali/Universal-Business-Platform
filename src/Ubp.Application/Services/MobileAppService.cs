using System.Globalization;
using System.Text.Json;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// أبلكيشن الموظفين (Android) — 0225. لا منطق أعمال جديد: كل عملية تمر بنفس خدمات الموقع
/// (صلاحيات اليوزر وفروعه)، وفوقها إعداد الشركة لما يظهر في الأبلكيشن من شاشات وأعمدة وعمليات.
/// </summary>
public sealed partial class MobileAppService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IMobileAppRepository _repository;
    private readonly ReservationService _reservations;
    private readonly BookingExecutionService _executions;
    private readonly MasterDataService _masterData;
    private readonly BranchService _branches;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public MobileAppService(IMobileAppRepository repository, ReservationService reservations,
        BookingExecutionService executions, MasterDataService masterData, BranchService branches,
        PermissionService permissions, AuditService audit)
    {
        _repository = repository; _reservations = reservations; _executions = executions;
        _masterData = masterData; _branches = branches; _permissions = permissions; _audit = audit;
    }

    // ───────── شاشة الويب «إعدادات أبلكيشن الموبايل» ─────────

    public async Task<MobileAppConfig> GetConfigAsync(ActorContext actor, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.MobileAppSettings, ActionCodes.View, ct: ct);
        return await GetConfigCoreAsync(ct);
    }

    public async Task SaveConfigAsync(ActorContext actor, MobileAppConfig config,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.MobileAppSettings, ActionCodes.Edit, ct: ct);
        var normalized = MobileAppCatalog.Normalize(config);
        if (normalized.Screens.Any(s => s.Enabled && s.Columns.Count == 0))
            throw new ValidationAppException("mobile_app.columns_required");
        var old = await GetConfigCoreAsync(ct);
        await _repository.SaveConfigJsonAsync(JsonSerializer.Serialize(normalized, Json),
            actor.UserId, ct);
        await _audit.WriteAsync(actor, "mobile_app_settings", "1", "UPDATE", old, normalized, ct);
    }

    public async Task<MobileAppConfig> GetConfigCoreAsync(CancellationToken ct = default)
    {
        var json = await _repository.GetConfigJsonAsync(ct);
        MobileAppConfig? saved = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { saved = JsonSerializer.Deserialize<MobileAppConfig>(json, Json); }
            catch (JsonException) { saved = null; }
        }
        return MobileAppCatalog.Normalize(saved);
    }

    // ───────── الأبلكيشن ─────────

    /// <summary>بيانات اليوزر والشاشات المتاحة له: مفعّلة في الإعدادات + لديه صلاحية عرضها.</summary>
    public async Task<object> GetProfileAsync(ActorContext actor, CancellationToken ct = default)
    {
        var config = await GetConfigCoreAsync(ct);
        var screens = new List<object>();
        foreach (var screen in config.Screens.Where(s => s.Enabled))
        {
            var definition = MobileAppCatalog.Find(screen.Key)!;
            if (!await _permissions.HasAsync(actor, definition.ScreenCode, ActionCodes.View, ct)) continue;
            var actions = new List<string>();
            foreach (var action in screen.Actions)
                if (await IsActionAllowedAsync(actor, definition, action, ct)) actions.Add(action);
            screens.Add(new { key = definition.Key, label = definition.Label, actions });
        }
        var branches = (await _branches.OptionsAsync(actor, ct))
            .Select(b => new MobileOptionItem(b.Id, b.NameAr)).ToList();
        return new { name = actor.Name ?? actor.Username, username = actor.Username, branches, screens };
    }

    public async Task<MobileReservationPage> ListReservationsAsync(ActorContext actor,
        string? search, IReadOnlyCollection<Guid>? branchIds, int page, bool openOnly,
        CancellationToken ct = default)
    {
        var screen = await RequireScreenAsync(MobileAppCatalog.Reservations, ct);
        var definition = MobileAppCatalog.Find(MobileAppCatalog.Reservations)!;
        var result = await _reservations.ListAsync(actor,
            new PageRequest { Page = page, PageSize = PageRequest.MaxPageSize }, null, false,
            string.IsNullOrWhiteSpace(search) ? null : search.Trim(), ct,
            branchIds is { Count: > 0 } ? branchIds : null, openOnly);
        var branchNames = screen.Columns.Contains("branch")
            ? (await _branches.OptionsAsync(actor, ct)).ToDictionary(b => b.Id, b => b.NameAr)
            : new Dictionary<Guid, string>();
        return new MobileReservationPage
        {
            Columns = screen.Columns
                .Select(k => new MobileColumn(k, definition.Columns.First(c => c.Key == k).Label)).ToList(),
            Items = result.Items.Select(r => new MobileReservationItem
            {
                BookingLineId = r.BookingLineId, BranchId = r.BranchId, RemainingQty = r.RemainingQty,
                Values = screen.Columns.ToDictionary(k => k, k => Value(k, r, branchNames))
            }).ToList(),
            Total = result.Total, Page = result.Page, PageSize = result.PageSize
        };
    }

    private static string? Value(string key, ReservationRow r, IReadOnlyDictionary<Guid, string> branches) =>
        key switch
        {
            "customer" => r.CustomerName,
            "item" => r.ItemName,
            "remaining" => Qty(r.RemainingQty),
            "due" => Money(r.UncollectedValue),
            "customer_code" => r.CustomerCode,
            "booking_no" => r.BookingNo,
            "booking_date" => r.BookingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "booked" => Qty(r.BookedQty),
            "consumed" => Qty(r.ConsumedQty),
            "unit_price" => Money(r.UnitPrice),
            "value" => Money(r.PaidAmount + r.UncollectedValue),
            "paid" => Money(r.PaidAmount),
            "expiry" => r.ExpiresAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "branch" => branches.GetValueOrDefault(r.BranchId),
            "notes" => r.BookingNotes,
            _ => null
        };

    private static string Qty(decimal value) => value.ToString("#,0.##", CultureInfo.InvariantCulture);
    private static string Money(decimal value) => value.ToString("#,0.00", CultureInfo.InvariantCulture);
}
