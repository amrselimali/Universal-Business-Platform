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
    IReadOnlyList<PayrollIssueText> DrainNotes();
}

/// <summary>
/// مزود تحصيل الفرع (0291) — متغير BRANCH_COLLECTION_TOTAL:
/// مجموع إيصالات القبض (غير الملغاة، وغير الناتجة عن تسوية حساب عميل)
/// + صافي تسويات العملاء (تحصيل موجب/استرداد سالب)
/// − تسويات الدكتور الخارجي (إيصال صرف is_shift_settlement)
/// + تحصيل جلسات الموظفين (total_amount، غير الملغاة — 0280)
/// + التحميلات على موظف/حساب (amount، غير الملغاة — 0283)
/// بنفس مكونات إجمالي محصّل تقرير الشفت وشروطه، مقصوصاً على فرع الموظف.
/// الجلسات والتحميلات لا تنشئ إيصال قبض (قيد يومية وسطر سداد بلا إيصال)،
/// فإضافتها لا تزدوج مع الإيصالات. الفترة = تاريخ إقفال الشفت (closed_at)
/// داخل نافذة المتغيرات، فالشفت المفتوح خارج الحساب ويُنبَّه عنه بكود
/// PAYROLL_BRANCH_COLLECTION_OPEN_SHIFT (تنبيه فقط، لا يمنع الدورة).
/// الإيصالات والجلسات والتحميلات مربوطة بالشفت (shift_id)؛ جلسة قديمة بلا
/// شفت تُنسب لأي شفت مقفول يغطي نافذته وقت إنشائها مرة واحدة (EXISTS)،
/// والتسويات بلا شفت فتُقصر على تاريخ إنشائها داخل النافذة.
/// لا يُقسم المبلغ بين أحد: كل مدير يقرأ كامل تحصيل فرعه بنسبته.
/// </summary>
public sealed class BranchCollectionPayrollDataProvider
    : PayrollDataProviderBase, IPayrollDataProviderNotes
{
    private readonly List<PayrollIssueText> _notes = new();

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
                SELECT s.id, s.opened_at, s.closed_at FROM cashier_shifts s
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
            ), employee_sessions AS (
                -- سطر تحصيل جلسة الموظف في تقرير الشفت: total_amount، بلا إيصال.
                SELECT es.total_amount AS amount
                FROM employee_sessions es
                WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
                  AND (EXISTS (SELECT 1 FROM closed_shifts cs
                               WHERE cs.id = es.shift_id)
                       OR (es.shift_id IS NULL
                           AND EXISTS (SELECT 1 FROM closed_shifts cs
                                       WHERE es.created_at >= cs.opened_at
                                         AND es.created_at <= cs.closed_at)))
            ), booking_charges AS (
                -- سطر تحميل على موظف/حساب في تقرير الشفت: amount، بلا إيصال.
                SELECT bc.amount AS amount
                FROM booking_charges bc
                JOIN closed_shifts cs ON cs.id = bc.shift_id
                WHERE bc.branch_id = @branchId AND bc.status <> 'cancelled'
            )
            SELECT COALESCE(SUM(amount), 0)
            FROM (SELECT amount FROM receipts
                  UNION ALL SELECT amount FROM settlements
                  UNION ALL SELECT amount FROM doctor_refunds
                  UNION ALL SELECT amount FROM employee_sessions
                  UNION ALL SELECT amount FROM booking_charges) t
            """, new { branchId, from = query.From, to = query.To }, cancellationToken: ct));

        var open = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM cashier_shifts s
            WHERE s.branch_id = @branchId
              AND s.status = 'open'
              AND s.opened_at::date <= @to
            """, new { branchId, to = query.To }, cancellationToken: ct));
        if (open > 0)
        {
            var note = new PayrollIssueText(PayrollBranchAdminFee.OpenShiftIssueCode,
                $"يوجد {open} شفت ما زال مفتوحاً في الفرع حتى " +
                $"{query.To:dd/MM/yyyy}، وتحصيل الفرع يُحسب من الشفتات " +
                "المقفلة فقط، فرسم إدارة الفرع أقل من الحقيقي حتى تُقفل " +
                "هذه الشفتات. أقفلها ثم أعد حساب الدورة.",
                $"There are {open} shift(s) still open in the branch up to " +
                $"{query.To:dd/MM/yyyy}, and branch collection counts closed " +
                "shifts only, so the branch management fee is understated " +
                "until they close. Close them, then recalculate the run.");
            if (!_notes.Contains(note)) _notes.Add(note);
        }
        return total;
    }

    public IReadOnlyList<PayrollIssueText> DrainNotes()
    {
        var notes = _notes.ToList();
        _notes.Clear();
        return notes;
    }
}
