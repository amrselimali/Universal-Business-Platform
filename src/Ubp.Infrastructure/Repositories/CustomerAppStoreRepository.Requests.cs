using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>طلبات التطبيق (حجز/شراء) والإحالة ومجموع المدفوع للعضوية.</summary>
public sealed partial class CustomerAppStoreRepository
{
    public async Task<Guid> CreateRequestAsync(CustomerAppRequest request, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO customer_app_requests (kind, account_id, customer_id, branch_id, catalog_id,
                offer_id, service_text, requested_start, notes)
            VALUES (@Kind, @AccountId, @CustomerId, @BranchId, @CatalogId, @OfferId, @ServiceText,
                @RequestedStart, @Notes)
            RETURNING id
            """, new
        {
            request.Kind, request.AccountId, request.CustomerId, request.BranchId, request.CatalogId,
            request.OfferId, request.ServiceText, RequestedStart = DbTime.Utc(request.RequestedStart),
            request.Notes
        }, cancellationToken: ct));
    }

    public async Task<int> CountPendingRequestsAsync(Guid accountId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*) FROM customer_app_requests WHERE account_id = @accountId AND status = 'pending'
            """, new { accountId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<CustomerAppRequest>> ListRequestsForAccountAsync(Guid accountId,
        int take, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppRequest>(new CommandDefinition(RequestSelect + "\n" + """
            WHERE r.account_id = @accountId
            ORDER BY r.created_at DESC
            LIMIT @take
            """, new { accountId, take }, cancellationToken: ct))).ToList();
    }

    public async Task<bool> CancelRequestAsync(Guid accountId, Guid requestId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_requests SET status = 'cancelled', handled_at = now()
            WHERE id = @requestId AND account_id = @accountId AND status = 'pending'
            """, new { accountId, requestId }, cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<CustomerAppRequest>> ListRequestsAsync(string? status, Guid? branchId,
        int take, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppRequest>(new CommandDefinition(RequestSelect + "\n" + """
            WHERE (@status::text IS NULL OR r.status = @status)
              AND (@branchId::uuid IS NULL OR r.branch_id = @branchId)
            ORDER BY (r.status = 'pending') DESC, r.created_at DESC
            LIMIT @take
            """, new { status, branchId, take }, cancellationToken: ct))).ToList();
    }

    public async Task<bool> HandleRequestAsync(Guid requestId, string status, string? staffNote, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_requests
            SET status = @status, staff_note = @staffNote, handled_by = @userId, handled_at = now()
            WHERE id = @requestId AND status = 'pending'
            """, new { requestId, status, staffNote, userId }, cancellationToken: ct)) == 1;
    }

    public async Task<decimal> SumPaidSinceAsync(IReadOnlyList<Guid> customerIds, DateOnly since,
        CancellationToken ct = default)
    {
        // نفس قواعد شاشة «مدفوعاتي»: القبض موجب والاسترداد سالب، بلا المعكوس.
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(CASE WHEN v.voucher_type = 'payment' THEN -v.total_amount
                                     ELSE v.total_amount END), 0)
            FROM vouchers v
            WHERE v.party_type = 'C' AND v.party_id = ANY(@ids)
              AND v.voucher_type IN ('receipt', 'payment')
              AND v.status IN ('draft', 'posted')
              AND NOT v.is_reversed AND COALESCE(v.receipt_type, 'ORIGINAL') <> 'REVERSAL'
              AND v.doc_date >= @since
            """, new { ids = customerIds.ToArray(), since = since.ToDateTime(TimeOnly.MinValue) },
            cancellationToken: ct));
    }

    public async Task<string> EnsureReferralCodeAsync(Guid accountId, Func<string> generate,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var existing = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT referral_code FROM customer_app_accounts WHERE id = @accountId",
            new { accountId }, cancellationToken: ct));
        if (!string.IsNullOrEmpty(existing)) return existing;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var code = generate();
            var saved = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE customer_app_accounts SET referral_code = @code
                WHERE id = @accountId AND referral_code IS NULL
                  AND NOT EXISTS (SELECT 1 FROM customer_app_accounts WHERE referral_code = @code)
                """, new { accountId, code }, cancellationToken: ct));
            if (saved == 1) return code;
        }
        throw new InvalidOperationException("customer_app.referral_code_failed");
    }

    public async Task<bool> CreateReferralAsync(Guid accountId, string friendName, string friendPhone,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO customer_app_referrals (account_id, friend_name, friend_phone)
            SELECT @accountId, @friendName, @friendPhone
            WHERE NOT EXISTS (SELECT 1 FROM customer_app_accounts WHERE phone = @friendPhone)
            ON CONFLICT (friend_phone) DO NOTHING
            """, new { accountId, friendName, friendPhone }, cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<CustomerAppReferral>> ListReferralsAsync(Guid? accountId, int take,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CustomerAppReferral>(new CommandDefinition("""
            SELECT f.id, f.account_id AS AccountId, a.phone AS ReferrerPhone, f.friend_name AS FriendName,
                   f.friend_phone AS FriendPhone, f.status, f.created_at AS CreatedAt
            FROM customer_app_referrals f
            JOIN customer_app_accounts a ON a.id = f.account_id
            WHERE (@accountId::uuid IS NULL OR f.account_id = @accountId)
            ORDER BY (f.status = 'pending') DESC, f.created_at DESC
            LIMIT @take
            """, new { accountId, take }, cancellationToken: ct))).ToList();
    }

    public async Task<bool> HandleReferralAsync(Guid referralId, string status, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_app_referrals SET status = @status, handled_by = @userId, handled_at = now()
            WHERE id = @referralId
            """, new { referralId, status, userId }, cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<(Guid CustomerId, Guid? BranchId)>> GetCustomerBranchesAsync(
        IReadOnlyList<Guid> customerIds, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<(Guid, Guid?)>(new CommandDefinition(
            "SELECT id, branch_id FROM customers WHERE id = ANY(@ids) ORDER BY created_at",
            new { ids = customerIds.ToArray() }, cancellationToken: ct))).ToList();
    }

    private const string RequestSelect = """
        SELECT r.id, r.kind, r.account_id AS AccountId, r.customer_id AS CustomerId,
               cu.name_ar AS CustomerName, a.phone, r.branch_id AS BranchId, br.name_ar AS BranchName,
               r.catalog_id AS CatalogId, c.title AS CatalogTitle, r.offer_id AS OfferId,
               o.title AS OfferTitle, r.service_text AS ServiceText, r.requested_start AS RequestedStart,
               r.notes, r.status, r.staff_note AS StaffNote, r.handled_at AS HandledAt,
               r.created_at AS CreatedAt
        FROM customer_app_requests r
        JOIN customer_app_accounts a ON a.id = r.account_id
        LEFT JOIN customers cu ON cu.id = r.customer_id
        LEFT JOIN branches br ON br.id = r.branch_id
        LEFT JOIN customer_app_catalog c ON c.id = r.catalog_id
        LEFT JOIN customer_app_offers o ON o.id = r.offer_id
        """;
}
