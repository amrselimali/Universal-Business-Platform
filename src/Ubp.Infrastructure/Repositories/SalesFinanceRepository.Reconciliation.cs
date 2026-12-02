using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تفاصيل فروق مطابقات المخزون/العملاء/الموردين (0229): تُشرح القيود اليدوية والمستندات
/// المُرحّلة بلا قيد (وما شابهها) كمصادر للفرق، ويُعرض الباقي «غير مفسَّر».
/// </summary>
public sealed partial class SalesFinanceRepository
{
    public async Task<ReconciliationDetail?> GetCheckReconciliationDetailAsync(string key,
        Guid? branchId, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        if (key is not ("stock" or "customers" or "suppliers")) return null;
        var toDate = to?.Date ?? DateTime.Today;
        var check = (await ReconcileAsync(branchId, from, to, ct)).First(c => c.Key == key);

        var detail = new ReconciliationDetail
        {
            Key = key, Title = key, From = from?.Date, To = toDate,
            DocumentValue = check.DocumentValue, GlValue = check.GlValue
        };

        await using var connection = await _factory.OpenAsync(ct);
        var components = new List<ReconciliationComponent>();
        var items = new List<ReconciliationItem>();

        if (key == "stock")
        {
            detail.Note = "stock_live";
            var manual = await ManualEntriesAsync(connection, branchId, toDate, "stock", ct);
            var net = manual.Sum(x => x.Net);
            if (net != 0)
                components.Add(new ReconciliationComponent { Key = "manual_entries", Amount = -net });
            items.AddRange(manual.Select(x => new ReconciliationItem
            {
                Kind = "manual_entry", DocNo = x.DocNo, DocDate = x.DocDate.Date,
                Status = "posted", Description = x.Description, Amount = -x.Net
            }));
        }
        else
        {
            detail.Note = "balance_as_of";
            var isCustomer = key == "customers";
            var manual = await ManualEntriesAsync(connection, branchId, toDate,
                isCustomer ? "customers" : "suppliers", ct);
            var net = manual.Sum(x => x.Net);
            // جانب الموردين يُعرض معكوسًا في المطابقة (دائن موجب).
            var manualEffect = isCustomer ? -net : net;
            if (manualEffect != 0)
                components.Add(new ReconciliationComponent
                { Key = "manual_entries", Amount = manualEffect });
            items.AddRange(manual.Select(x => new ReconciliationItem
            {
                Kind = "manual_entry", DocNo = x.DocNo, DocDate = x.DocDate.Date,
                Status = "posted", Description = x.Description,
                Amount = isCustomer ? -x.Net : x.Net
            }));

            // مستندات مرحّلة بلا قيد: في جانب المستندات وليست في الأستاذ.
            var unpostedEffect = await AddUnpostedDocumentsAsync(connection, detail, items,
                branchId, toDate, isCustomer, ct);
            if (unpostedEffect != 0)
                components.Add(new ReconciliationComponent
                { Key = "documents_without_entries", Amount = unpostedEffect });
        }

        detail.Components = components;
        detail.Items = items;
        return detail;
    }

    private sealed record ManualRow(string? DocNo, DateTime DocDate, string Description,
        decimal Net);

    /// <summary>القيود اليدوية على حسابات/أطراف المطابقة حتى التاريخ (صافي مدين − دائن).</summary>
    private static async Task<IReadOnlyList<ManualRow>> ManualEntriesAsync(
        NpgsqlConnection connection, Guid? branchId, DateTime toDate, string scope,
        CancellationToken ct)
    {
        var partyFilter = scope switch
        {
            "customers" => "l.customer_id IS NOT NULL",
            "suppliers" => "l.supplier_id IS NOT NULL",
            _ => "EXISTS (SELECT 1 FROM posting_defaults p WHERE p.account_id = l.account_id " +
                 "AND p.setting_key = 'stock_inventory')"
        };
        return (await connection.QueryAsync<ManualRow>(new CommandDefinition($"""
            SELECT e.reference AS DocNo, e.entry_date::timestamp AS DocDate,
                   COALESCE(e.description, '') AS Description,
                   ROUND(SUM(l.debit - l.credit), 2) AS Net
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND e.source_type = 'manual'
              AND l.entry_date <= @to AND {partyFilter}
              AND (@branchId::uuid IS NULL OR l.branch_id = @branchId::uuid)
            GROUP BY e.id, e.reference, e.entry_date, e.description, e.created_at
            ORDER BY e.entry_date
            """, new { branchId, to = toDate }, cancellationToken: ct))).ToList();
    }

    /// <summary>يضيف مستندات الفترة المُرحّلة بلا قيد ويُرجع أثرها على الفرق.</summary>
    private static async Task<decimal> AddUnpostedDocumentsAsync(NpgsqlConnection connection,
        ReconciliationDetail detail, List<ReconciliationItem> items, Guid? branchId,
        DateTime toDate, bool isCustomer, CancellationToken ct)
    {
        var from = detail.From ?? new DateTime(2000, 1, 1);
        var docType = isCustomer ? "sales_invoice" : "purchase_invoice";
        var partyType = isCustomer ? "C" : "S";
        var voucherType = isCustomer ? "receipt" : "payment";
        var invoices = (await connection.QueryAsync<(string? DocNo, DateTime DocDate, decimal Total)>(
            new CommandDefinition("""
            SELECT doc_no AS DocNo, doc_date::timestamp AS DocDate, total AS Total
            FROM commercial_documents
            WHERE doc_type = @docType AND status = 'posted' AND journal_entry_id IS NULL
              AND doc_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId::uuid)
            ORDER BY doc_date
            """, new { docType, from, to = toDate, branchId }, cancellationToken: ct))).ToList();
        var vouchers = (await connection.QueryAsync<(string? DocNo, DateTime DocDate, decimal Total)>(
            new CommandDefinition("""
            SELECT doc_no AS DocNo, doc_date::timestamp AS DocDate, total_amount AS Total
            FROM vouchers
            WHERE voucher_type = @voucherType AND status = 'posted' AND journal_entry_id IS NULL
              AND party_type = @partyType
              AND doc_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR branch_id = @branchId::uuid)
            ORDER BY doc_date
            """, new { voucherType, partyType, from, to = toDate, branchId },
            cancellationToken: ct))).ToList();

        var effect = 0m;
        foreach (var invoice in invoices)
        {
            var amount = isCustomer ? invoice.Total : -invoice.Total;
            effect += amount;
            items.Add(new ReconciliationItem
            {
                Kind = "posted_no_entry", DocNo = invoice.DocNo,
                DocDate = invoice.DocDate.Date, Status = "posted", Amount = amount
            });
        }
        foreach (var voucher in vouchers)
        {
            var amount = isCustomer ? -voucher.Total : voucher.Total;
            effect += amount;
            items.Add(new ReconciliationItem
            {
                Kind = "posted_no_entry", DocNo = voucher.DocNo,
                DocDate = voucher.DocDate.Date, Status = "posted", Amount = amount
            });
        }
        return Math.Round(effect, 2, MidpointRounding.AwayFromZero);
    }

    // قيم محايدة للفلاتر الفارغة (كل الفروع/بلا حدود زمنية) — تطابق فهرس الاعتماد الفريد.
    private static readonly DateTime AckMinDate = new(1, 1, 1);
    private static readonly DateTime AckMaxDate = new(9999, 12, 31);

    public async Task<IReadOnlyList<DifferenceAcknowledgement>> ListDifferenceAcknowledgementsAsync(
        Guid? branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<DifferenceAcknowledgement>(new CommandDefinition("""
            SELECT a.id AS Id, a.scope_kind AS ScopeKind, a.scope_key AS ScopeKey,
                   a.branch_id AS BranchId, a.period_from AS PeriodFrom, a.period_to AS PeriodTo,
                   a.difference AS Difference, a.note AS Note,
                   a.acknowledged_by AS AcknowledgedBy, u.name AS AcknowledgedByName,
                   a.acknowledged_at AS AcknowledgedAt
            FROM posting_center_difference_acks a
            LEFT JOIN users u ON u.id = a.acknowledged_by
            WHERE (@branchId::uuid IS NULL OR @branchId::uuid = @allBranches
                   OR a.branch_id = @branchId::uuid OR a.branch_id = @allBranches)
            ORDER BY a.acknowledged_at DESC
            """, new
        {
            branchId, allBranches = Guid.Empty
        }, cancellationToken: ct))).ToList();
    }

    public async Task UpsertDifferenceAcknowledgementAsync(Guid id, DifferenceAckInput input,
        Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO posting_center_difference_acks
                (id, scope_kind, scope_key, branch_id, period_from, period_to, difference, note,
                 acknowledged_by, acknowledged_at)
            VALUES (@id, @scopeKind, @scopeKey, @branchId, @periodFrom, @periodTo, @difference,
                    @note, @userId, now())
            ON CONFLICT (scope_kind, scope_key, branch_id, period_from, period_to)
            DO UPDATE SET difference = EXCLUDED.difference,
                          note = EXCLUDED.note,
                          acknowledged_by = EXCLUDED.acknowledged_by,
                          acknowledged_at = now()
            """, new
        {
            id, scopeKind = input.ScopeKind, scopeKey = input.ScopeKey,
            branchId = input.BranchId ?? Guid.Empty,
            periodFrom = input.PeriodFrom ?? AckMinDate, periodTo = input.PeriodTo ?? AckMaxDate,
            difference = Math.Round(input.Difference, 2, MidpointRounding.AwayFromZero),
            note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim(),
            userId
        }, cancellationToken: ct));
    }

    public async Task<bool> ClearDifferenceAcknowledgementAsync(string scopeKind, string scopeKey,
        Guid? branchId, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM posting_center_difference_acks
            WHERE scope_kind = @scopeKind AND scope_key = @scopeKey
              AND branch_id = @branchId AND period_from = @periodFrom AND period_to = @periodTo
            """, new
        {
            scopeKind, scopeKey, branchId = branchId ?? Guid.Empty,
            periodFrom = from ?? AckMinDate, periodTo = to ?? AckMaxDate
        }, cancellationToken: ct)) > 0;
    }
}