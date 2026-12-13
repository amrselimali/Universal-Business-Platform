using Dapper;
using Npgsql;

namespace Ubp.Infrastructure.Repositories;

/// <summary>إنهاء تحميلات الشفت عند اعتماد مراجعته — 0283.</summary>
public sealed partial class BookingChargeRepository
{
    /// <summary>
    /// بعد ترحيل قيود الشفت المسودة (PostDeferredAsync) داخل معاملة الاعتماد:
    /// يُنشأ صف خصم المرتب (<c>employee_penalties</c>، kind='booking_charge') لكل تحميل
    /// موظف مرحّل قيدُه — هنا فقط، لأن محرك المرتبات لا يفحص حالة القيد فإنشاؤه مبكرًا
    /// يعني خصمًا قبل الاعتماد. idempotent بالفريد الجزئي على source_line_id، فإعادة
    /// الاعتماد/الفتح أو ترحيل المسودات المتبقية لا تنشئ خصمًا ثانيًا. ثم تُعلَّم
    /// تحميلات الشفت المرحّلة (موظف وحساب) posted مع ربط صف الخصم.
    /// لا بند مرتب جديد: الخصم يمر ببند PENALTY_DEDUCTION القائم وحده.
    /// </summary>
    internal static async Task FinalizeShiftChargesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid shiftId, Guid userId, CancellationToken ct)
    {
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO employee_penalties
                (branch_id, doc_no, doc_date, employee_id, kind, source_type, source_line_id,
                 journal_entry_id, debit_account_id, credit_account_id, amount, notes,
                 created_by)
            SELECT bc.branch_id, bc.doc_no, bc.doc_date, bc.employee_id, 'booking_charge',
                   'booking_charge', l.id, bc.journal_entry_id, bc.debit_account_id,
                   bc.credit_account_id, bc.amount,
                   left('تحميل جلسة محجوزة على موظف — نوع الحساب: '
                        || CASE bc.employee_charge_type
                               WHEN 'treatment' THEN 'علاجي'
                               WHEN 'penalty' THEN 'جزائي'
                               ELSE 'جلسات موظفين' END
                        || ' — العميل: ' || c.name_ar
                        || ' — حجز: ' || COALESCE(b.doc_no, ''), 500),
                   @userId
            FROM booking_charges bc
            JOIN journal_entries je ON je.id = bc.journal_entry_id AND je.status = 'posted'
            JOIN journal_entry_lines l ON l.entry_id = je.id AND l.debit > 0
                                      AND l.employee_id = bc.employee_id
            JOIN customers c ON c.id = bc.customer_id
            JOIN bookings b ON b.id = bc.booking_id
            WHERE bc.shift_id = @shiftId AND bc.charge_kind = 'employee'
              AND bc.status IN ('draft', 'posted')
            ON CONFLICT (source_line_id) WHERE source_type = 'booking_charge' DO NOTHING
            """, new { shiftId, userId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_charges bc
            SET status = 'posted', posted_at = COALESCE(bc.posted_at, now()),
                posted_by = COALESCE(bc.posted_by, @userId),
                penalty_id = COALESCE(bc.penalty_id,
                    (SELECT p.id FROM employee_penalties p
                     JOIN journal_entry_lines l ON l.id = p.source_line_id
                     WHERE p.source_type = 'booking_charge'
                       AND l.entry_id = bc.journal_entry_id AND l.debit > 0
                     LIMIT 1))
            WHERE bc.shift_id = @shiftId AND bc.status IN ('draft', 'posted')
              AND EXISTS (SELECT 1 FROM journal_entries je
                          WHERE je.id = bc.journal_entry_id AND je.status = 'posted')
            """, new { shiftId, userId }, tx, cancellationToken: ct));
    }
}
