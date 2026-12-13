using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// رصيد الخزينة الحالي ومنع الصرف بدون رصيد: المتاح = الرصيد المُرحَّل على حساب الخزينة
/// + صافي حركات اليوم/الشفت من القيود **المسودة** (مصروف/قبض/صرف/تحويل لم يُعتمد بعد — 0220)
/// + حركة السندات المسودة التي لم يُنشأ لها قيد بعد − مصروفات تشغيلية مسودة لم تُرحَّل.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    /// <summary>
    /// قفل صف الخزينة (<c>SELECT ... FOR UPDATE</c>) داخل معاملة الكاتب قبل
    /// حساب الرصيد المتاح (المشكلة 13): يمنع دفعتين متزامنتين على الخزينة نفسها
    /// من اجتياز فحص الرصيد معاً على القيمة نفسها ثم الترحيل فوقها فيتجاوز
    /// الرصيد. القفل صفٌّ واحد لكل استدعاء وبترتيب ثابت (صف الخزينة وحده)،
    /// ومهلة انتظار قصيرة (5 ثوانٍ) فيُرفض الانتظار الطويل بخطأ صريح بدل
    /// التعليق؛ والقفل المكرر داخل نفس المعاملة على الصف نفسه لا يضر (المعاملة
    /// تملكه أصلاً). بلا معاملة يُتخطى القفل — لا ترحيل لاحق داخلها ليحميه.
    /// ملاحظة ترتيب: هذا هو موضع القفل الوحيد على صف الخزينة في الكود كله،
    /// فيُقفل دائماً قبل أي كتابة في معاملة الفحص-ثم-الترحيل نفسها (مصروفات
    /// تشغيلية، صرف مرتبات، سلف).
    /// </summary>
    private static async Task LockTreasuryRowAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, CancellationToken ct)
    {
        if (tx is null) return;
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL lock_timeout = '5s'",
            transaction: tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT 1 FROM treasuries WHERE id = @treasuryId FOR UPDATE",
            new { treasuryId }, tx, cancellationToken: ct));
    }

    internal static async Task<decimal> TreasuryAvailableBalanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid? excludeExpenseId, CancellationToken ct)
    {
        // داخل معاملة: اقفل صف الخزينة قبل الحساب ليبقى الرصيد المحسوب صالحاً
        // حتى الترحيل في المعاملة نفسها.
        await LockTreasuryRowAsync(connection, tx, treasuryId, ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT ROUND(
                -- (١) الرصيد المُرحَّل على حساب الخزينة (قيود مرحّلة فقط)
                COALESCE((SELECT SUM(l.debit - l.credit)
                          FROM journal_entry_lines l
                          JOIN journal_entries e ON e.id = l.entry_id
                          WHERE e.status = 'posted' AND l.account_id = t.account_id
                            AND (t.is_company_wide OR e.branch_id = t.branch_id
                                 OR EXISTS (SELECT 1 FROM treasury_branches tb
                                            WHERE tb.treasury_id = t.id
                                              AND tb.branch_id = e.branch_id))), 0)
                -- (٢) صافي حركات اليوم/الشفت المعلّقة كمسودة (شفت مفتوح أو بانتظار اعتماد المراجعة)
                + COALESCE((SELECT SUM(l.debit - l.credit)
                            FROM journal_entry_lines l
                            JOIN journal_entries e ON e.id = l.entry_id
                            WHERE e.status = 'draft' AND l.account_id = t.account_id
                              AND (t.is_company_wide OR e.branch_id = t.branch_id
                                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                                              WHERE tb.treasury_id = t.id
                                                AND tb.branch_id = e.branch_id))
                              AND (e.shift_id IS NOT NULL OR e.entry_date >= CURRENT_DATE)
                              AND (@excludeId::uuid IS NULL
                                   OR e.source_type <> 'operating_expense'
                                   OR e.source_id IS DISTINCT FROM @excludeId::uuid)), 0)
                -- (٣) سندات لم يُنشأ لها قيد بعد (مسودة أو «مرحّلة بلا قيد») — بلا ازدواج مع البند ٢
                + COALESCE((SELECT SUM(CASE
                            WHEN v.voucher_type = 'receipt' THEN v.total_amount - v.provider_fee_total
                            WHEN v.voucher_type = 'payment' THEN -v.total_amount
                            WHEN v.voucher_type = 'transfer' AND v.treasury_id = t.id
                                 THEN -(v.total_amount + v.fee_total)
                            WHEN v.voucher_type = 'transfer' AND v.to_treasury_id = t.id
                                 THEN v.total_amount
                            ELSE 0 END)
                      FROM vouchers v
                      WHERE v.journal_entry_id IS NULL AND v.status IN ('draft', 'posted')
                        AND (v.treasury_id = t.id OR v.to_treasury_id = t.id)), 0)
                -- (٤) مصروفات تشغيلية مسودة لم تُرحَّل بعد (بلا قيد)
                - COALESCE((SELECT SUM(o.total_amount) FROM operating_expenses o
                            WHERE o.treasury_id = t.id AND o.status = 'DRAFT'
                              AND (@excludeId::uuid IS NULL OR o.id <> @excludeId::uuid)), 0)
            , 2)
            FROM treasuries t WHERE t.id = @treasuryId
            """, new { treasuryId, excludeId = excludeExpenseId }, tx, cancellationToken: ct));
    }

    /// <summary>
    /// المتاح داخل **شفت مفتوح** = «أول المدة» + صافي **حركة الشفت الفعلية** (إيصالات/صرف/تحويلات/
    /// تسليمات/سلف/تسويات وسيط — مرحّلة أو مسودة) − مصروفات تشغيلية مسودة لم تُرحَّل
    /// **ولم تُخصم ضمناً في أول المدة** (انظر استعلام المسودات أدناه).
    /// خزينة الشركة المشتركة قد تكون متابَعة في **عدة شفتات مفتوحة** (فرع لكل شفت) فتُجمع حركتها،
    /// وإلا ظهر رصيدها صفرًا في فرع ويُرفض الصرف خطأً.
    /// يعيد null إذا لا يوجد شفت مفتوح لهذه الخزينة (فتُستخدم معادلة الأستاذ + المسودات).
    /// </summary>
    private static async Task<decimal?> OpenShiftCashAvailableAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid? excludeExpenseId, CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<(Guid ShiftId, Guid BranchId,
            DateTimeOffset OpenedAt, decimal OpeningBalance)>(new CommandDefinition("""
            SELECT s.id AS ShiftId, s.branch_id AS BranchId, s.opened_at AS OpenedAt,
                   -- «أول المدة» الفعلي (آخر نقد معدود) وإن لم يوجد صفّ عدّ: رصيد الأستاذ لحظة الفتح.
                   COALESCE(c.opening_cash,
                            (SELECT SUM(l.debit - l.credit)
                             FROM journal_entry_lines l
                             JOIN journal_entries e ON e.id = l.entry_id
                             WHERE e.status = 'posted' AND l.account_id = t.account_id
                               AND e.created_at < s.opened_at
                               AND e.branch_id = s.branch_id),
                            0) AS OpeningBalance
            FROM cashier_shifts s
            JOIN treasuries t ON t.id = @treasuryId
                             AND (t.is_company_wide OR t.branch_id = s.branch_id
                                  OR EXISTS (SELECT 1 FROM treasury_branches tb
                                             WHERE tb.treasury_id = t.id
                                               AND tb.branch_id = s.branch_id))
            LEFT JOIN shift_cash_counts c ON c.shift_id = s.id AND c.treasury_id = t.id
            WHERE s.status = 'open'
            """, new { treasuryId }, tx, cancellationToken: ct))).ToList();
        if (rows.Count == 0) return null;

        var total = 0m;
        foreach (var row in rows)
            total += row.OpeningBalance + await TreasuryRepository.TreasuryMovementAsync(connection,
                tx, treasuryId, row.BranchId, row.ShiftId, row.OpenedAt, null, ct);

        // المسودة تُخصم هنا مرة واحدة فقط إن لم تكن مخصومة ضمناً في «أول المدة»:
        // النقدية خرجت فعلياً عند إنشاء المسودة، فمسودة قديمة أُنشئت قبل فتح الشفت
        // الحالي لفرعها وكان بعدها عدّ نقدي في إغلاق شفت سابق لنفس الفرع (وهو مصدر
        // أول المدة) مخصومة أصلاً في أول المدة — خصمها هنا ثانيةً هو الخصم المزدوج
        // الذي كان يظهر المتاح سالباً. أما مسودة داخل الشفت الحالي، أو قبل فتحه بلا
        // عدّ لاحق لها (أول المدة من الأستاذ أو من عدّ سابق لإنشائها)، أو في فرع بلا
        // شفت مفتوح للخزينة، فليست في أول المدة المجموعة أعلاه وتُخصم هنا كاملة —
        // فلا ازدواج ولا صرف فوق النقد الفعلي. إعادة فتح الشفت لا تغيّر opened_at،
        // فمسودة أُنشئت أثناء الشفت أو بين إغلاقه وإعادة فتحه تُخصم هنا كالمعتاد.
        var draftExpenses = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(o.total_amount), 0) FROM operating_expenses o
            WHERE o.treasury_id = @treasuryId AND o.status = 'DRAFT'
              AND (@excludeId::uuid IS NULL OR o.id <> @excludeId::uuid)
              AND NOT EXISTS (
                    SELECT 1
                    FROM cashier_shifts cur
                    JOIN treasuries t ON t.id = o.treasury_id
                                     AND (t.is_company_wide OR t.branch_id = cur.branch_id
                                          OR EXISTS (SELECT 1 FROM treasury_branches tb
                                                     WHERE tb.treasury_id = t.id
                                                       AND tb.branch_id = cur.branch_id))
                    JOIN shift_cash_counts cc ON cc.shift_id = cur.id
                                             AND cc.treasury_id = o.treasury_id
                                             AND cc.opening_cash IS NOT NULL
                    JOIN shift_cash_counts pc ON pc.treasury_id = o.treasury_id
                                             AND pc.counted_cash IS NOT NULL
                    JOIN cashier_shifts prev ON prev.id = pc.shift_id
                                            AND prev.status = 'closed'
                                            AND prev.branch_id = o.branch_id
                                            AND prev.closed_at >= o.created_at
                                            AND prev.closed_at < cur.opened_at
                    WHERE cur.status = 'open' AND cur.branch_id = o.branch_id
                      AND o.created_at < cur.opened_at)
            """, new { treasuryId, excludeId = excludeExpenseId }, tx, cancellationToken: ct));

        return Math.Round(total - draftExpenses, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// لا يُسمح بالصرف إن كان رصيد الخزينة الحالي لا يغطي قيمة المصروف — مع بيان
    /// المتاح والمطلوب واسم الخزينة في الرسالة.
    /// internal ليعيد صرفُ المرتبات (البند 1) استخدام نفس المانع — لا نسخة ثانية منه.
    /// </summary>
    internal static async Task EnsureTreasuryCoversAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? treasuryId, decimal total, Guid? excludeExpenseId,
        CancellationToken ct)
    {
        // آجل على حساب المورد: لا صرف نقدي من خزينة.
        if (treasuryId is not { } id) return;
        total = Math.Round(total, 2, MidpointRounding.AwayFromZero);
        if (total <= 0) return;

        // اقفل صف الخزينة أولاً — قبل أي قراءة للرصيد — ليبقى الفحص والترحيل
        // اللاحق في المعاملة نفسها ذريين تجاه أي فحص موازٍ (المشكلة 13).
        await LockTreasuryRowAsync(connection, tx, id, ct);

        // داخل شفت مفتوح: النقد المتوقع فعليًا (أول المدة + صافي حركة اليوم حتى لو مسودات).
        var available = await OpenShiftCashAvailableAsync(connection, tx, id, excludeExpenseId, ct)
                        ?? await TreasuryAvailableBalanceAsync(connection, tx, id,
                            excludeExpenseId, ct);
        if (available >= total) return;

        var name = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT name_ar FROM treasuries WHERE id = @id", new { id }, tx,
            cancellationToken: ct)) ?? "";
        throw new ValidationAppException("validation.expense_treasury_balance",
            new Dictionary<string, string>
            {
                ["treasury"] = name,
                ["available"] = available.ToString("N2"),
                ["required"] = total.ToString("N2")
            });
    }

    private static Task EnsureTreasuryCoversAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, OperatingExpenseInput input, Guid? excludeExpenseId,
        CancellationToken ct) =>
        EnsureTreasuryCoversAsync(connection, tx, input.TreasuryId,
            input.Lines.Sum(l => l.Amount), excludeExpenseId, ct);
}
