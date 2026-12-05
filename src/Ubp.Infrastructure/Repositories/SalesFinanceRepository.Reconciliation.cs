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
            var partyFilter = isCustomer ? "l.customer_id IS NOT NULL" : "l.supplier_id IS NOT NULL";

            // كل قيود الأستاذ المرحّلة على الطرف حتى التاريخ — مجمّعة لكل قيد مع بياناته.
            var glRows = (await connection.QueryAsync<GlEntryRow>(new CommandDefinition($"""
                SELECT e.source_type AS SourceType, e.reference AS DocNo,
                       e.entry_date::timestamp AS DocDate,
                       COALESCE(e.description, '') AS Description,
                       ROUND(SUM(l.debit - l.credit), 2) AS Net
                FROM journal_entry_lines l
                JOIN journal_entries e ON e.id = l.entry_id
                WHERE e.status = 'posted' AND {partyFilter} AND l.entry_date <= @to
                  AND (@branchId::uuid IS NULL OR l.branch_id = @branchId::uuid)
                GROUP BY e.id, e.source_type, e.reference, e.entry_date, e.description, e.created_at
                ORDER BY e.entry_date
                """, new { branchId, to = toDate }, cancellationToken: ct))).ToList();

            // اتجاه العرض: العملاء (مدين موجب)، الموردون (دائن موجب) — مطابق للمطابقة.
            decimal GlContrib(decimal net) => isCustomer ? net : -net;
            var bySource = glRows.GroupBy(r => r.SourceType)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Net));
            decimal SourceNet(string source) => bySource.TryGetValue(source, out var value) ? value : 0m;

            // مبالغ جانب المستندات: نفس نطاق المطابقة تمامًا (كل المستندات حتى «إلى» بلا حد أدنى)،
            // وإلا خرجت مستندات ما قبل الفترة من التفكيك وظهرت كفرق «غير مفسَّر» — 0229.
            var docs = await DocumentSidesAsync(connection, branchId, new DateTime(1, 1, 1),
                toDate, isCustomer, ct);

            void AddGap(string key, decimal docsContribution, string sourceType)
            {
                var gap = Math.Round(docsContribution - GlContrib(SourceNet(sourceType)), 2,
                    MidpointRounding.AwayFromZero);
                if (gap == 0) return;
                components.Add(new ReconciliationComponent { Key = key, Amount = gap });
                // سطر مستقل يوضّح مقدار فرق المصدر نفسه (مستندات مقابل قيود).
                items.Add(new ReconciliationItem
                {
                    Kind = key, Amount = gap, Status = "posted"
                });
                // سطور القيود نفسها للمصدر (ببياناتها) ليتضح من أين جاء الفرق.
                items.AddRange(glRows.Where(r => r.SourceType == sourceType).Select(x =>
                    new ReconciliationItem
                    {
                        Kind = "source_" + x.SourceType, DocNo = x.DocNo,
                        DocDate = x.DocDate.Date, Status = "posted",
                        Description = x.Description,
                        Amount = Math.Round(-GlContrib(x.Net), 2, MidpointRounding.AwayFromZero)
                    }));
            }

            // فروق المستندات مقابل قيودها (تخصيصات/ترحيل ناقص) لكل مصدر.
            AddGap("gap_invoice", docs.Invoices, "invoice");
            if (isCustomer)
            {
                AddGap("gap_execution", docs.Executions, "execution");
                // سندات القبض: فرق **لكل سند** (المستند مقابل قيده) بدل مبلغ مجمّع.
                var receiptGaps = await ReceiptGapsAsync(connection, branchId, toDate, ct);
                var voucherGapTotal = 0m;
                foreach (var receipt in receiptGaps)
                {
                    var gap = Math.Round(-receipt.DocsAmount - receipt.GlNet, 2,
                        MidpointRounding.AwayFromZero);
                    if (gap == 0) continue;
                    voucherGapTotal += gap;
                    items.Add(new ReconciliationItem
                    {
                        Kind = receipt.ReceiptType == "REVERSAL"
                            ? "gap_voucher_reversal" : "gap_voucher_doc",
                        DocNo = receipt.DocNo, DocDate = receipt.DocDate.Date,
                        Status = receipt.Status, Amount = gap
                    });
                }
                if (voucherGapTotal != 0)
                    components.Add(new ReconciliationComponent
                    {
                        Key = "gap_voucher",
                        Amount = Math.Round(voucherGapTotal, 2, MidpointRounding.AwayFromZero)
                    });
            }
            else
            {
                AddGap("gap_voucher", -docs.Payments, "voucher");
                AddGap("gap_operating_expense", docs.Expenses, "operating_expense");
                AddGap("gap_purchase_return", -docs.Returns, "purchase_return");
            }

            // كل قيد على الطرف من مصدر لا يقابله مستند في هذه المطابقة ⇒ سطر مستقل بسبب الفرق.
            foreach (var group in glRows.Where(r => r.SourceType is not ("invoice" or "voucher"
                         or "execution" or "operating_expense" or "purchase_return"))
                     .GroupBy(r => r.SourceType))
            {
                var groupAmount = Math.Round(-group.Sum(x => GlContrib(x.Net)), 2,
                    MidpointRounding.AwayFromZero);
                if (groupAmount != 0)
                    components.Add(new ReconciliationComponent
                    { Key = "source_" + group.Key, Amount = groupAmount });
                items.AddRange(group.Select(x => new ReconciliationItem
                {
                    Kind = "source_" + x.SourceType, DocNo = x.DocNo, DocDate = x.DocDate.Date,
                    Status = "posted", Description = x.Description,
                    Amount = Math.Round(-GlContrib(x.Net), 2, MidpointRounding.AwayFromZero)
                }));
            }
        }

        detail.Components = components;
        detail.Items = items;
        return detail;
    }

    private sealed record ManualRow(string? DocNo, DateTime DocDate, string Description,
        decimal Net);

    private sealed record GlEntryRow(string SourceType, string? DocNo, DateTime DocDate,
        string Description, decimal Net);

    private sealed record ReceiptGap(string? DocNo, DateTime DocDate, string? Status,
        decimal DocsAmount, decimal GlNet, string? ReceiptType);

    /// <summary>كل سند قبض (بلا تسويات) مع مبلغه في المستندات وأثره في الأستاذ — لبيان فرقه.</summary>
    private static async Task<IReadOnlyList<ReceiptGap>> ReceiptGapsAsync(
        NpgsqlConnection connection, Guid? branchId, DateTime to, CancellationToken ct) =>
        (await connection.QueryAsync<ReceiptGap>(new CommandDefinition("""
            SELECT v.doc_no AS DocNo, v.doc_date::timestamp AS DocDate, v.status AS Status,
                   ROUND(v.total_amount - v.fee_total, 2) AS DocsAmount,
                   COALESCE(ROUND(SUM(l.debit - l.credit), 2), 0) AS GlNet,
                   v.receipt_type AS ReceiptType
            FROM vouchers v
            LEFT JOIN journal_entries e ON e.source_type = 'voucher' AND e.source_id = v.id
                                       AND e.status = 'posted'
            LEFT JOIN journal_entry_lines l ON l.entry_id = e.id AND l.customer_id IS NOT NULL
            WHERE v.voucher_type = 'receipt' AND v.party_type = 'C' AND v.status = 'posted'
              AND v.doc_date <= @to
              AND NOT v.is_shift_settlement
              AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                              WHERE bs.voucher_id = v.id)
              AND (@branchId::uuid IS NULL OR v.branch_id = @branchId::uuid)
            GROUP BY v.id, v.doc_no, v.doc_date, v.status, v.total_amount, v.fee_total,
                     v.receipt_type
            """, new { branchId, to }, cancellationToken: ct))).ToList();

    private sealed record DocSides(decimal Invoices, decimal Receipts, decimal Expenses,
        decimal Returns, decimal Payments, decimal Executions);

    /// <summary>مبالغ جانب المستندات (نفس اشتقاق المطابقة) داخل الفترة للطرف.</summary>
    private static async Task<DocSides> DocumentSidesAsync(NpgsqlConnection connection,
        Guid? branchId, DateTime from, DateTime to, bool isCustomer, CancellationToken ct)
    {
        var docType = isCustomer ? "sales_invoice" : "purchase_invoice";
        var invoices = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(d.total), 0) FROM commercial_documents d
            WHERE d.doc_type = @docType AND d.status = 'posted'
              AND d.doc_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR d.branch_id = @branchId::uuid)
            """, new { docType, from, to, branchId }, cancellationToken: ct));

        var voucherType = isCustomer ? "receipt" : "payment";
        var partyType = isCustomer ? "C" : "S";
        // إيصالات القبض بالصافي المقيَّد على حساب العميل (بعد عمولة التحصيل)،
        // وسندات الصرف بالإجمالي (تُقيَّد على المورد بالإجمالي).
        var voucherExpr = isCustomer ? "v.total_amount - v.fee_total" : "v.total_amount";
        // تسويات حسابات العملاء وتسويات الشفت إعادة تصنيف داخلية (صافيها صفر) ⇒ تُستبعد.
        var voucherExtra = isCustomer
            ? "AND NOT v.is_shift_settlement AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs WHERE bs.voucher_id = v.id)"
            : "";
        var vouchers = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition($"""
            SELECT COALESCE(SUM({voucherExpr}), 0)
            FROM vouchers v
            WHERE v.status = 'posted' AND v.voucher_type = @voucherType
              AND v.party_type = @partyType
              AND v.doc_date BETWEEN @from AND @to
              {voucherExtra}
              AND (@branchId::uuid IS NULL OR v.branch_id = @branchId::uuid)
            """, new { voucherType, partyType, from, to, branchId }, cancellationToken: ct));

        var expenses = isCustomer ? 0m : await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
            SELECT COALESCE(SUM(o.total_amount), 0) FROM operating_expenses o
            WHERE o.status = 'POSTED' AND o.doc_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR o.branch_id = @branchId::uuid)
            """, new { from, to, branchId }, cancellationToken: ct));
        var returns = isCustomer ? 0m : await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
            SELECT COALESCE(SUM(r.total_amount), 0) FROM purchase_returns r
            WHERE r.status = 'POSTED' AND r.doc_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR r.branch_id = @branchId::uuid)
            """, new { from, to, branchId }, cancellationToken: ct));

        // الخدمات المنفَّذة للعميل = مستند إيراد (نفس قيود التنفيذ المُرحّلة).
        var executions = !isCustomer ? 0m : await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND e.source_type = 'execution'
              AND l.customer_id IS NOT NULL AND l.entry_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR l.branch_id = @branchId::uuid)
            """, new { from, to, branchId }, cancellationToken: ct));

        return new DocSides(invoices, isCustomer ? vouchers : 0m, expenses, returns,
            isCustomer ? 0m : vouchers, executions);
    }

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

}