using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// عملاء فيس بوك: تسجيل ومتابعة فقط، منفصلون عن العملاء العاديين حتى التكويد.
/// سطر واحد لكل رقم تليفون؛ إعادة تسجيل الرقم تحدّث السطر وتحفظ سجلًا تاريخيًا.
/// </summary>
public sealed class FacebookCustomerService
{
    private readonly IFacebookCustomerRepository _repository;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public FacebookCustomerService(IFacebookCustomerRepository repository,
        PermissionService permissions, AuditService audit)
    {
        _repository = repository; _permissions = permissions; _audit = audit;
    }

    public async Task<PagedResult<FacebookCustomer>> ListAsync(ActorContext actor,
        FacebookCustomerFilter filter, PageRequest page, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.View, ct: ct);
        var allowed = actor.IsSuperAdmin ? null : actor.AllowedBranchIds.ToArray();
        try { return await _repository.ListAsync(filter, allowed, page, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    /// <summary>
    /// بحث صف الإضافة برقم التليفون أولًا: إن كان مسجلًا يُحمَّل سطره الحالي
    /// للتحديث في نفس السطر، وإن لم يكن يُنشأ سطر جديد عند الحفظ.
    /// </summary>
    public async Task<FacebookCustomer?> FindByPhoneAsync(ActorContext actor,
        string phone, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.Create, ct: ct);
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var row = await _repository.GetByPhoneAsync(phone.Trim(), ct);
        if (row is null) return null;
        return actor.IsSuperAdmin || actor.CanAccessBranch(row.BranchId) ? row : null;
    }

    /// <summary>تسجيل من صف الإضافة: رقم جديد يُنشأ، وموجود يُحدَّث في سطره.</summary>
    public async Task<(FacebookCustomer Row, bool Created)> RegisterAsync(
        ActorContext actor, FacebookCustomerInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.Create, ct: ct);
        Normalize(actor, input);
        try
        {
            var result = await _repository.RegisterAsync(input, actor.UserId, ct);
            await _audit.WriteAsync(actor, "facebook_customers", result.Row.Id.ToString(),
                result.Created ? "INSERT" : "UPDATE", null, result.Row, ct);
            return result;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    public async Task<FacebookCustomer> UpdateAsync(ActorContext actor, Guid id, int version,
        FacebookCustomerInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.Edit, ct: ct);
        Normalize(actor, input);
        try
        {
            var row = await _repository.UpdateAsync(id, version, input, actor.UserId, ct);
            await _audit.WriteAsync(actor, "facebook_customers", id.ToString(), "UPDATE",
                null, row, ct);
            return row;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    public async Task<IReadOnlyList<FacebookCustomerHistoryEntry>> HistoryAsync(
        ActorContext actor, Guid id, string fieldName, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.View, ct: ct);
        var row = await GetVisibleAsync(actor, id, ct);
        return await _repository.HistoryAsync(row.Id, fieldName, ct);
    }

    /// <summary>
    /// ربط السطر بالعميل العادي بعد إنشائه بحوار العميل العادي نفسه
    /// (بنفس اشتراطاته)؛ الحالة تتحول «تم التكويد» ولا يُكوَّد مرتين.
    /// </summary>
    public async Task<FacebookCustomer> LinkConvertedAsync(ActorContext actor, Guid id,
        Guid customerId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.ConvertCustomer, ct: ct);
        var existing = await GetVisibleAsync(actor, id, ct);
        if (existing.IsConverted)
            throw new ValidationAppException(
                "validation.facebook_customer_already_converted");
        try
        {
            var row = await _repository.LinkCustomerAsync(id, customerId, actor.UserId, ct);
            await _audit.WriteAsync(actor, "facebook_customers", id.ToString(), "UPDATE",
                existing, row, ct);
            return row;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    public async Task<IReadOnlyList<FacebookCustomerBookingRow>> BookingsAsync(
        ActorContext actor, Guid id, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.View, ct: ct);
        var row = await GetVisibleAsync(actor, id, ct);
        return row.CustomerId is { } customerId
            ? await _repository.BookingsAsync(customerId, ct)
            : Array.Empty<FacebookCustomerBookingRow>();
    }

    public async Task<IReadOnlyList<FacebookCustomerPaymentRow>> PaymentsAsync(
        ActorContext actor, Guid id, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.FacebookCustomers,
            ActionCodes.View, ct: ct);
        var row = await GetVisibleAsync(actor, id, ct);
        return row.CustomerId is { } customerId
            ? await _repository.PaymentsAsync(customerId, ct)
            : Array.Empty<FacebookCustomerPaymentRow>();
    }

    private async Task<FacebookCustomer> GetVisibleAsync(ActorContext actor, Guid id,
        CancellationToken ct)
    {
        var row = await _repository.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, row.BranchId);
        return row;
    }

    private static void Normalize(ActorContext actor, FacebookCustomerInput input)
    {
        input.Name = input.Name?.Trim() ?? "";
        input.Phone = input.Phone?.Trim() ?? "";
        input.InterestedService = string.IsNullOrWhiteSpace(input.InterestedService)
            ? null : input.InterestedService.Trim();
        input.Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();
        if (input.Name.Length == 0)
            throw new ValidationAppException("validation.name_required");
        if (input.Phone.Length == 0)
            throw new ValidationAppException("validation.customer_phone_required");
        // «رد العميل» إجباري إنشاءً وتحديثًا؛ السطور القائمة برد فارغ لا تتأثر
        // ولا تُحذف، لكن أي تحديث جديد لها يلزمه رد. التكويد لا يمر هنا.
        if (input.Notes is null)
            throw new ValidationAppException(
                "validation.facebook_customer_reply_required");
        if (input.BranchId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        // «تم التكويد» لا تُختار يدويًا أبدًا.
        if (!FacebookCustomerStatuses.IsManual(input.Status))
            throw new ValidationAppException("validation.facebook_customer_status");
        BranchScope.Ensure(actor, input.BranchId);
    }
}
