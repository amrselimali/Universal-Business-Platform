using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// إنشاء قيد صرف السلفة وترحيله — نفس كود <c>CreateAndPostAsync</c> حرفياً
    /// (يُعاد استخدامه عند الصرف بعد الاعتماد في <c>ApproveAndDisburseAsync</c>):
    /// مدين حساب السلفة / دائن حساب الخزينة أو المقاصة، مع بوابة الشفت كما هي —
    /// من شاشة «سلف وجزاءات الموظفين» فوري دائماً (0232)، ومن شاشة المصروفات
    /// التشغيلية مسودة على الشفت المفتوح تُعتمد مع اعتماد المراجعة (0220).
    /// </summary>
    internal static async Task<Guid> CreateDisbursementEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid advanceId, string docNo, DateTime docDate,
        decimal amount, Guid chargeAccount, Guid creditAccount, bool postImmediately,
        Guid userId, CancellationToken ct)
    {
        var entryId = Guid.CreateVersion7();
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'cash' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var description = $"سلفة موظف {docNo}";
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'employee_advance', @id, @amount, @amount, @userId)
            """, new { entryId, journalId, branchId, date = docDate.Date,
                docNo, description, id = advanceId, amount, userId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @charge, @description, @amount, 0, @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @branchId, @date)
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
                charge = chargeAccount, credit = creditAccount, description,
                amount, branchId, date = docDate.Date }, tx,
            cancellationToken: ct));

        if (!postImmediately
            && await ShiftPostingGate.TryDeferAsync(connection, tx, branchId, entryId, ct))
        {
            // مسودة مرتبطة بالشفت — لا ترحيل الآن.
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
                cancellationToken: ct));
        }

        return entryId;
    }

    public async Task<EmployeeAdvance?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<EmployeeAdvance>(new CommandDefinition("""
            SELECT a.id AS Id, a.branch_id AS BranchId, b.name_ar AS BranchName, a.doc_no AS DocNo,
                   a.doc_date AS DocDate, a.employee_id AS EmployeeId,
                   CASE WHEN e.is_senior_management AND NOT @canViewSenior
                        THEN 'موظف إدارة عليا' ELSE e.name_ar END AS EmployeeName,
                   a.treasury_id AS TreasuryId, t.name_ar AS TreasuryName,
                   a.treasury_method_id AS TreasuryMethodId, m.name_ar AS MethodName,
                   a.charge_account_id AS ChargeAccountId, acc.name_ar AS ChargeAccountName,
                   a.amount AS Amount, a.status AS Status, a.journal_entry_id AS JournalEntryId,
                   a.notes AS Notes, a.created_at AS CreatedAt, a.posted_at AS PostedAt,
                   a.created_by AS CreatedBy, a.approved_by AS ApprovedBy,
                   a.approved_at AS ApprovedAt,
                   a.requested_installments AS RequestedInstallments,
                   a.credit_account_id AS CreditAccountId
            FROM employee_advances a
            JOIN branches b ON b.id = a.branch_id
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN treasuries t ON t.id = a.treasury_id
            LEFT JOIN treasury_methods m ON m.id = a.treasury_method_id
            JOIN accounts acc ON acc.id = a.charge_account_id
            WHERE a.id = @id
            """, new { id, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<EmployeeAdvance>> ListAsync(Guid branchId, DateTime? from,
        DateTime? to, int limit = 200, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<EmployeeAdvance>(new CommandDefinition("""
            SELECT a.id AS Id, a.branch_id AS BranchId, a.doc_no AS DocNo, a.doc_date AS DocDate,
                   a.employee_id AS EmployeeId,
                   CASE WHEN e.is_senior_management AND NOT @canViewSenior
                        THEN 'موظف إدارة عليا' ELSE e.name_ar END AS EmployeeName,
                   a.treasury_id AS TreasuryId,
                   t.name_ar AS TreasuryName, a.charge_account_id AS ChargeAccountId,
                   acc.name_ar AS ChargeAccountName, a.amount AS Amount, a.status AS Status,
                   a.notes AS Notes, a.created_at AS CreatedAt
            FROM employee_advances a
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN treasuries t ON t.id = a.treasury_id
            JOIN accounts acc ON acc.id = a.charge_account_id
            WHERE a.branch_id = @branchId
              AND (@from::date IS NULL OR a.doc_date >= @from)
              AND (@to::date IS NULL OR a.doc_date <= @to)
            ORDER BY a.created_at DESC
            LIMIT @limit
            """, new { branchId, from, to, limit, canViewSenior = CanViewSenior },
            cancellationToken: ct))).ToList();
    }
}
