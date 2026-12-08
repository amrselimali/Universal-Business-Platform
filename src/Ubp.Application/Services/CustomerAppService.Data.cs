using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;

namespace Ubp.Application.Services;

/// <summary>
/// بيانات العميل في التطبيق. النطاق دائمًا من <see cref="CustomerAppIdentity.CustomerIds"/> (من الجلسة)،
/// والحقول المخفية بالإعدادات تُعاد null فلا تصل للتطبيق أصلًا.
/// </summary>
public sealed partial class CustomerAppService
{
    private const int HistoryLimit = 100;
    private static readonly TimeSpan ExpiringWindow = TimeSpan.FromDays(14);

    public async Task<CustomerAppHome> GetHomeAsync(CustomerAppIdentity identity,
        CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        var rows = await LoadReservationsAsync(identity, ct);
        var now = DateTimeOffset.UtcNow;
        var home = new CustomerAppHome
        {
            Name = await _repository.GetDisplayNameAsync(identity.CustomerIds, ct) ?? "",
            RemainingSessions = settings.ShowPackages ? rows.Sum(r => Math.Max(r.RemainingQty, 0)) : 0,
            ActivePackages = settings.ShowPackages ? rows.Count(r => r.RemainingQty > 0) : 0,
            DueAmount = settings.ShowBalance && settings.ShowPaidAndDue
                ? rows.Sum(r => Math.Max(r.UncollectedValue, 0)) : null,
            ExpiringSoon = settings.ShowPackages && settings.ShowExpiry
                ? rows.Count(r => r.RemainingQty > 0 && r.ExpiresAt is { } e &&
                                  e > now && e - now <= ExpiringWindow)
                : 0
        };
        if (settings.ShowAppointments)
        {
            var next = (await _repository.ListUpcomingAppointmentsAsync(identity.CustomerIds, now, 1, ct))
                .FirstOrDefault();
            home.NextAppointment = next is null ? null : Shape(next, settings);
        }
        return home;
    }

    public async Task<IReadOnlyList<CustomerAppPackage>> ListPackagesAsync(
        CustomerAppIdentity identity, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowPackages);
        var branches = await _repository.GetBranchNamesAsync(ct);
        return (await LoadReservationsAsync(identity, ct))
            .OrderByDescending(r => r.RemainingQty > 0).ThenByDescending(r => r.BookingDate)
            .Select(r => new CustomerAppPackage
            {
                BranchName = settings.ShowBranch ? branches.GetValueOrDefault(r.BranchId) : null,
                BookingNo = r.BookingNo, BookingDate = r.BookingDate, ItemName = r.ItemName,
                BookedQty = r.BookedQty, ConsumedQty = r.ConsumedQty,
                RemainingQty = Math.Max(r.RemainingQty, 0),
                UnitPrice = settings.ShowUnitPrice ? r.UnitPrice : null,
                PackageValue = settings.ShowPackageValue ? r.PaidAmount + r.UncollectedValue : null,
                PaidAmount = settings.ShowPaidAndDue ? r.PaidAmount : null,
                DueAmount = settings.ShowPaidAndDue ? r.UncollectedValue : null,
                ExpiresAt = settings.ShowExpiry ? r.ExpiresAt : null
            }).ToList();
    }

    public async Task<IReadOnlyList<CustomerAppSession>> ListSessionsAsync(
        CustomerAppIdentity identity, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowSessions);
        var rows = await _repository.ListSessionsAsync(identity.CustomerIds, HistoryLimit, ct);
        foreach (var row in rows)
        {
            if (!settings.ShowBranch) row.BranchName = null;
            if (!settings.ShowEmployee) row.EmployeeName = null;
        }
        return rows;
    }

    public async Task<IReadOnlyList<CustomerAppPayment>> ListPaymentsAsync(
        CustomerAppIdentity identity, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowPayments);
        var rows = await _repository.ListPaymentsAsync(identity.CustomerIds, HistoryLimit, ct);
        if (!settings.ShowBranch)
            foreach (var row in rows) row.BranchName = null;
        return rows;
    }

    public async Task<IReadOnlyList<CustomerAppAppointment>> ListAppointmentsAsync(
        CustomerAppIdentity identity, CancellationToken ct = default)
    {
        var settings = await ReadyAsync(identity, ct);
        Require(settings.ShowAppointments);
        return (await _repository.ListUpcomingAppointmentsAsync(identity.CustomerIds,
                DateTimeOffset.UtcNow, HistoryLimit, ct))
            .Select(a => Shape(a, settings)).ToList();
    }

    /// <summary>كل شاشات البيانات مغلقة حتى يغيّر العميل كلمة المرور المؤقتة.</summary>
    private async Task<CustomerAppSettings> ReadyAsync(CustomerAppIdentity identity,
        CancellationToken ct)
    {
        if (identity.MustChangePassword)
            throw new ForbiddenException("customer_app.must_change_password");
        return await _admin.GetSettingsCoreAsync(ct);
    }

    private static void Require(bool enabled)
    {
        if (!enabled) throw new ForbiddenException("customer_app.section_disabled");
    }

    private static CustomerAppAppointment Shape(CustomerAppAppointment a, CustomerAppSettings s)
    {
        if (!s.ShowBranch) a.BranchName = null;
        if (!s.ShowEmployee) a.EmployeeName = null;
        return a;
    }

    private async Task<List<ReservationRow>> LoadReservationsAsync(CustomerAppIdentity identity,
        CancellationToken ct)
    {
        var all = new List<ReservationRow>();
        foreach (var customerId in identity.CustomerIds)
        {
            for (var page = 1; page <= 40; page++)
            {
                var result = await _reservations.ListAsync(
                    new PageRequest { Page = page, PageSize = PageRequest.MaxPageSize },
                    Array.Empty<Guid>(), customerId, onlyRemaining: false, ct: ct, openOnly: true);
                // حماية إضافية: لا يُقبل أي سطر لا يخص العميل حتى لو تغيّر الاستعلام مستقبلًا.
                all.AddRange(result.Items.Where(r => r.CustomerId == customerId));
                if (page * result.PageSize >= result.Total || result.Items.Count == 0) break;
            }
        }
        return all;
    }
}
