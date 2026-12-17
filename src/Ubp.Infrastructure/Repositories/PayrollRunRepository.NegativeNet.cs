using Dapper;
using Npgsql;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// صفوف سلف «الصافي السالب» (0313): سلفة واحدة لكل (دورة، موظف) مصدرها الدورة،
/// تُنشأ مسودة عند الحساب، وتُثبَّت وتُرحَّل مع الدورة، وتُلغى معها. كل الاستعلامات
/// مقيّدة بالمصدر 'payroll_negative_net' فلا تمسّ أي سلفة يدوية أو مطالبة تسوية.
/// </summary>
public sealed partial class PayrollRunRepository
{
    /// <summary>قيمة عمود المصدر لسلف الصافي السالب.</summary>
    public const string NegativeNetSourceKind = "payroll_negative_net";

    /// <summary>
    /// إنشاء/تحديث سلفة الصافي السالب لهذا الموظف في هذه الدورة — idempotent:
    /// الصف فريد بـ(الدورة، الموظف) فتحدّثه إعادة الحساب ولا تُكرّره. الصف المرحّل
    /// لا يُلمس هنا (عكسه مسار الترحيل)، والصف الملغى يُعاد فتحه إن لم يُسدَّد منه شيء.
    /// القسط الواحد يُستبدل (superseded_at) لا يُحذف، ويُكتب للموظف غير المنتهية
    /// خدمته فقط — المنتهية خدمته يُحصَّل من شاشة السلف.
    /// </summary>
    public async Task<Guid> UpsertNegativeNetAdvanceAsync(Guid payrollRunId, Guid employeeId,
        Guid branchId, decimal amount, DateOnly docDate, DateOnly? dueDate, string notes,
        Guid? userId, CancellationToken ct = default)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "Negative net advance must be positive.");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            var existing = await connection.QuerySingleOrDefaultAsync<NegativeNetAdvanceRow>(new CommandDefinition("""
                SELECT id AS Id, employee_id AS EmployeeId, branch_id AS BranchId, amount AS Amount,
                       status AS Status, journal_entry_id AS JournalEntryId
                FROM employee_advances
                WHERE source_run_id = @payrollRunId AND employee_id = @employeeId
                """, new { payrollRunId, employeeId }, tx, cancellationToken: ct));

            Guid id;
            if (existing is null)
            {
                var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                    SELECT next_document_number('EMPLOYEE_ADVANCE'::varchar, @branchId::uuid,
                                                @docDate::date, 'ADV'::varchar, 6::smallint)
                    """, new { branchId, docDate }, tx, cancellationToken: ct));
                id = Guid.CreateVersion7();
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO employee_advances
                        (id, branch_id, doc_no, doc_date, employee_id, treasury_id,
                         treasury_method_id, charge_account_id, amount, status, notes,
                         created_by, source_kind, source_run_id)
                    VALUES (@id, @branchId, @docNo, @docDate, @employeeId, NULL, NULL,
                            NULL, @amount, 'draft', @notes, @userId,
                            'payroll_negative_net', @payrollRunId)
                    """, new { id, branchId, docNo, docDate, employeeId, amount, notes, userId,
                        payrollRunId }, tx, cancellationToken: ct));
            }
            else
            {
                id = existing.Id;
                // المرحّلة لا تُعدَّل (عكسها مسار إعادة الفتح) — والمطالب بها (مسددة
                // جزئياً) تبقى كما هي فلا نُعيد كتابة دين حُصِّل منه شيء.
                if (existing.Status is "posted" or "approved") return id;
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE employee_advances
                       SET amount = @amount, branch_id = @branchId, doc_date = @docDate,
                           notes = @notes, status = 'draft'
                     WHERE id = @id
                    """, new { id, amount, branchId, docDate, notes }, tx, cancellationToken: ct));
            }

            // القسط الواحد: إحلال لا حذف (0240) — القديم يُحال ثم يُدرج الجديد.
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE employee_advance_installments
                   SET superseded_at = now()
                 WHERE advance_id = @id AND superseded_at IS NULL
                """, new { id }, tx, cancellationToken: ct));
            if (dueDate is { } due)
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO employee_advance_installments
                        (id, advance_id, no, due_date, amount, paid_amount, status)
                    VALUES (@rowId, @id, 1, @due, @amount, 0, 'open')
                    """, new { rowId = Guid.CreateVersion7(), id, due, amount }, tx,
                    cancellationToken: ct));

            await tx.CommitAsync(ct);
            return id;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>سلف الصافي السالب الخاصة بالدورة (أي حالة) مع بيانات الموظف للعرض.</summary>
    public async Task<IReadOnlyList<NegativeNetAdvanceRow>> ListNegativeNetAdvancesAsync(
        Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await ListNegativeNetAdvancesAsync(connection, null, payrollRunId, ct);
    }

    /// <summary>سرد سلف الصافي السالب داخل اتصال/معاملة خارجية (لترحيلها أو عكسها ذرياً).</summary>
    public async Task<IReadOnlyList<NegativeNetAdvanceRow>> ListNegativeNetAdvancesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = await connection.QueryAsync<NegativeNetAdvanceRow>(new CommandDefinition("""
            SELECT a.id AS Id, a.employee_id AS EmployeeId, a.branch_id AS BranchId,
                   a.amount AS Amount, a.status AS Status, a.journal_entry_id AS JournalEntryId,
                   e.code AS EmployeeCode, e.name_ar AS EmployeeName,
                   COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                             WHERE s.advance_id = a.id), 0) AS SettledAmount
            FROM employee_advances a
            LEFT JOIN employees e ON e.id = a.employee_id
            WHERE a.source_run_id = @payrollRunId
              AND a.source_kind = 'payroll_negative_net'
            ORDER BY e.code
            """, new { payrollRunId }, tx, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>إلغاء مسودات سلف الصافي السالب للدورة (إلغاء الدورة أو إعادة حساب بلا صافي سالب).</summary>
    public async Task<int> CancelDraftNegativeNetAdvancesAsync(Guid payrollRunId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await CancelDraftNegativeNetAdvancesAsync(connection, null, payrollRunId, ct);
    }

    /// <summary>إلغاء المسودات داخل اتصال/معاملة خارجية — المرحّلة تُترك لعكس ترحيلها.</summary>
    public async Task<int> CancelDraftNegativeNetAdvancesAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid payrollRunId, CancellationToken ct = default)
    {
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances
               SET status = 'cancelled'
             WHERE source_run_id = @payrollRunId
               AND source_kind = 'payroll_negative_net'
               AND status = 'draft'
            """, new { payrollRunId }, tx, cancellationToken: ct));
    }

    /// <summary>إلغاء مسودة سلفة واحدة (إعادة حساب أظهرت أن صافي الموظف لم يعد سالباً).</summary>
    public async Task CancelNegativeNetAdvanceAsync(Guid advanceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances
               SET status = 'cancelled'
             WHERE id = @advanceId AND status = 'draft'
            """, new { advanceId }, cancellationToken: ct));
    }

    /// <summary>تثبيت السلفة بعد ترحيل قيدها: الحالة posted والحساب والقيد.</summary>
    public async Task MarkNegativeNetAdvancePostedAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid advanceId, Guid journalEntryId, Guid chargeAccountId,
        Guid? userId, CancellationToken ct = default)
    {
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances
               SET status = 'posted', journal_entry_id = @journalEntryId,
                   charge_account_id = @chargeAccountId,
                   posted_at = now(), posted_by = @userId
             WHERE id = @advanceId AND status = 'draft'
            """, new { advanceId, journalEntryId, chargeAccountId, userId }, tx,
            cancellationToken: ct));
    }

    /// <summary>
    /// إلغاء سلف الصافي السالب المرحّلة عند عكس ترحيل الدورة: تُعاد صفوفها
    /// (id + قيدها) لعكس القيود أولاً في نفس المعاملة، ثم تُلغى الحالة.
    /// السلف التي حُصِّل منها شيء لا تُلمس (دين قائم لا يجوز إسقاطه).
    /// </summary>
    public async Task<IReadOnlyList<NegativeNetAdvanceRow>> CancelPostedNegativeNetAdvancesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid payrollRunId,
        CancellationToken ct = default)
    {
        var rows = (await connection.QueryAsync<NegativeNetAdvanceRow>(new CommandDefinition("""
            SELECT a.id AS Id, a.employee_id AS EmployeeId, a.branch_id AS BranchId,
                   a.amount AS Amount, a.status AS Status, a.journal_entry_id AS JournalEntryId,
                   COALESCE((SELECT SUM(s.amount) FROM employee_advance_settlements s
                             WHERE s.advance_id = a.id), 0) AS SettledAmount
            FROM employee_advances a
            WHERE a.source_run_id = @payrollRunId
              AND a.source_kind = 'payroll_negative_net'
              AND a.status = 'posted'
            """, new { payrollRunId }, tx, cancellationToken: ct))).ToList();

        var reversible = rows.Where(x => x.SettledAmount <= 0).ToList();
        if (reversible.Count == 0) return reversible;

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances
               SET status = 'cancelled'
             WHERE source_run_id = @payrollRunId
               AND source_kind = 'payroll_negative_net'
               AND status = 'posted'
               AND id = ANY(@ids)
            """, new { payrollRunId, ids = reversible.Select(x => x.Id).ToArray() }, tx,
            cancellationToken: ct));
        return reversible;
    }
}

/// <summary>صف سلفة صافي سالب مع بيانات الموظف والمحصَّل منها — 0313.</summary>
public sealed class NegativeNetAdvanceRow
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid BranchId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = "";
    public Guid? JournalEntryId { get; set; }
    public decimal SettledAmount { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeName { get; set; }
}
