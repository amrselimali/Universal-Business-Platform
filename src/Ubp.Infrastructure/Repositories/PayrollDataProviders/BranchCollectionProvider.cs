using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تنبيهات يقرأها المزود أثناء الدورة ويعيدها بعدها (مثل شفت مفتوح) — 0291.
/// لا تغيير في عقد IPayrollDataProvider: المزود الذي لا ينفّذ هذه الواجهة
/// لا يتغير سلوكه إطلاقاً.
/// </summary>
public interface IPayrollDataProviderNotes
{
    /// <summary>يعيد التنبيهات المتراكمة ويُفرغها (مرة واحدة لكل دورة).</summary>
    IReadOnlyList<string> DrainNotes();
}

/// <summary>
/// مزود تحصيل الفرع (0291) — متغير BRANCH_COLLECTION_TOTAL:
/// مجموع إيصالات القبض (غير الملغاة، وغير الناتجة عن تسوية حساب عميل)
/// + صافي تسويات العملاء (تحصيل موجب/استرداد سالب)
/// − تسويات الدكتور الخارجي (إيصال صرف is_shift_settlement)
/// بنفس شروط تقرير الشفت حرفياً، مقصوصاً على فرع الموظف.
/// الفترة = تاريخ إقفال الشفت (closed_at) داخل نافذة المتغيرات، فالشفت المفتوح
/// خارج الحساب ويُنبَّه عنه بكود PAYROLL_BRANCH_COLLECTION_OPEN_SHIFT (تنبيه
/// فقط، لا يمنع الدورة). الإيصالات مربوطة بالشفت عبر vouchers.shift_id (0110)،
/// والتسويات بلا شفت فتُقصر على تاريخ إنشائها داخل النافذة.
/// لا يُقسم المبلغ بين أحد: كل مدير يقرأ كامل تحصيل فرعه بنسبته.
/// </summary>
public sealed class BranchCollectionPayrollDataProvider
    : PayrollDataProviderBase, IPayrollDataProviderNotes
{
    private readonly List<string> _notes = new();

    public BranchCollectionPayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.BranchCollection.Code;
    public override string VariableName =>
        PayrollProviderCatalog.BranchCollection.VariableName;

    public override async Task<decimal> ReadAsync(PayrollProviderQuery query,
        CancellationToken ct = default)
    {
        if (query.BranchId is not { } branchId) return 0m;
        await using var connection = await Factory.OpenAsync(ct);
        var total = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            WITH closed_shifts AS (
                SELECT s.id FROM cashier_shifts s
                WHERE s.branch_id = @branchId
                  AND s.closed_at IS NOT NULL
                  AND s.closed_at::date BETWEEN @from AND @to
            ), receipts AS (
                SELECT v.total_amount AS amount
                FROM vouchers v
                JOIN closed_shifts cs ON cs.id = v.shift_id
                WHERE v.voucher_type = 'receipt' AND v.status <> 'cancelled'
                  AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                                  WHERE bs.voucher_id = v.id)
            ), settlements AS (
                SELECT CASE WHEN cl.direction = 'collect' THEN cl.amount
                            WHEN cl.direction = 'refund' THEN -cl.amount
                            WHEN v.id IS NOT NULL THEN -v.total_amount
                            ELSE 0 END AS amount
                FROM customer_account_settlements s
                LEFT JOIN customer_account_settlement_cash_lines cl
                       ON cl.settlement_id = s.id
                LEFT JOIN vouchers v ON v.id = s.voucher_id
                WHERE s.branch_id = @branchId
                  AND s.created_at::date BETWEEN @from AND @to
            ), doctor_refunds AS (
                SELECT (-v.total_amount) AS amount
                FROM vouchers v
                WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
                  AND v.is_shift_settlement AND v.status <> 'cancelled'
                  AND v.created_at::date BETWEEN @from AND @to
            )
            SELECT COALESCE(SUM(amount), 0)
            FROM (SELECT amount FROM receipts
                  UNION ALL SELECT amount FROM settlements
                  UNION ALL SELECT amount FROM doctor_refunds) t
            """, new { branchId, from = query.From, to = query.To }, cancellationToken: ct));

        var open = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM cashier_shifts s
            WHERE s.branch_id = @branchId
              AND s.status = 'open'
              AND s.opened_at::date <= @to
            """, new { branchId, to = query.To }, cancellationToken: ct));
        if (open > 0)
        {
            var note = $"{PayrollBranchAdminFee.OpenShiftIssueCode}: branch {branchId}: " +
                $"{open} shift(s) still open up to {query.To:yyyy-MM-dd}; branch collection " +
                "counts closed shifts only, so the admin fee is understated until they close.";
            if (!_notes.Contains(note)) _notes.Add(note);
        }
        return total;
    }

    public IReadOnlyList<string> DrainNotes()
    {
        var notes = _notes.ToList();
        _notes.Clear();
        return notes;
    }
}

/// <summary>
/// مزود نسبة الإدارة (0291) — متغير ADMIN_FEE_PERCENT:
/// نسبة الموظف على فرعه من جدول payroll_branch_admin_rates، وصفر لمن لا سجل
/// له أو سجله معطّل أو لم يسر بعد. الفرع من استعلام الموظف نفسه، فلا يقرأ
/// أحد نسبة فرع غيره، والبوابة الأولى تبقى تفعيل بند نسبة الإدارة في ملفه.
/// </summary>
public sealed class BranchAdminRatePayrollDataProvider : PayrollDataProviderBase
{
    public BranchAdminRatePayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.BranchAdminRate.Code;
    public override string VariableName =>
        PayrollProviderCatalog.BranchAdminRate.VariableName;

    public override async Task<decimal> ReadAsync(PayrollProviderQuery query,
        CancellationToken ct = default)
    {
        if (query.BranchId is not { } branchId) return 0m;
        await using var connection = await Factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE((
                SELECT r.percent FROM payroll_branch_admin_rates r
                WHERE r.employee_id = @employeeId
                  AND r.branch_id = @branchId
                  AND r.is_active
                  AND (r.effective_from IS NULL OR r.effective_from <= @to)
                ORDER BY r.effective_from DESC NULLS LAST
                LIMIT 1), 0)
            """, new { employeeId = query.EmployeeId, branchId, to = query.To },
            cancellationToken: ct));
    }
}
