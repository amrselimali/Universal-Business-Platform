using Dapper;
using Npgsql;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed class PayrollSettlementLineInput
{
    public string LineType { get; init; } = "EARNING";
    public string Description { get; init; } = "";
    public decimal Amount { get; init; }
    public string? CalculationBasis { get; init; }
}

public sealed class PayrollSettlementSave
{
    public Guid EmployeeId { get; init; }
    public DateOnly TerminationDate { get; init; }
    public DateOnly SettlementDate { get; init; }
    public string SettlementType { get; init; } = "END_OF_SERVICE";
    public decimal TotalEntitlements { get; init; }
    public decimal TotalDeductions { get; init; }
    public decimal NetSettlement { get; init; }
    public decimal LeavePayment { get; init; }
    public decimal GratuityAmount { get; init; }
    public decimal TaxAmount { get; init; }
    public decimal InsuranceAmount { get; init; }
    /// <summary>صافي شهر الإنهاء المحاكى (0258 — لزوم قاعدة شهر الإنهاء، المشكلة 4).</summary>
    public decimal NetSalary { get; init; }
    public string? Note { get; init; }
    public Guid? ApprovedBy { get; init; }
    /// <summary>منشئ التسوية (0246 — لزوم فصل المهام عند الاعتماد).</summary>
    public Guid? CreatedBy { get; init; }
    public IReadOnlyList<PayrollSettlementLineInput> Lines { get; init; } =
        Array.Empty<PayrollSettlementLineInput>();
}

public sealed class PayrollSettlementSummary
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeName { get; set; } = "";
    public DateOnly TerminationDate { get; set; }
    public decimal NetSettlement { get; set; }
    public string Status { get; set; } = "";
    public string SettlementType { get; set; } = "";
    public DateTime? PaidAt { get; set; }
}

/// <summary>تسوية نهائية كاملة مع سطورها — للعرض والاعتماد والصرف.</summary>
public sealed class PayrollSettlementDetail
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeName { get; set; } = "";
    public DateOnly TerminationDate { get; set; }
    public DateOnly SettlementDate { get; set; }
    public string Status { get; set; } = "";
    public string SettlementType { get; set; } = "";
    public decimal TotalEntitlements { get; set; }
    public decimal TotalDeductions { get; set; }
    public decimal NetSettlement { get; set; }
    public decimal LeavePayment { get; set; }
    public decimal GratuityAmount { get; set; }
    /// <summary>صافي شهر الإنهاء المحاكى (0258 — المشكلة 4).</summary>
    public decimal NetSalary { get; set; }
    /// <summary>هل شمل قيد استحقاق التسوية صافي شهر الإنهاء (0258 — المشكلة 4).</summary>
    public bool IncludesMonthNet { get; set; }
    /// <summary>صف سلفة المطالبة المنشأ عند الاعتماد، إن وُجد (0258 — المشكلة 11).</summary>
    public Guid? ClaimAdvanceId { get; set; }
    /// <summary>حالة ملف المرتب قبل الإنهاء + نشاط الموظف قبل الإنهاء (0258 —
    /// تُستعادان عند إلغاء تسوية معتمدة، المشكلة 2).</summary>
    public string? PrevProfileStatus { get; set; }
    public bool? PrevEmployeeActive { get; set; }
    public Guid? CreatedBy { get; set; }
    public Guid? ApprovedBy { get; set; }
    public Guid? JournalEntryId { get; set; }
    public Guid? SettlementJournalId { get; set; }
    /// <summary>قيود تصفية التسوية كلها (0259 — الطفيفة 1: قيد لكل فرع)؛
    /// <c>SettlementJournalId</c> يحتفظ بالأول فقط للتوافق.</summary>
    public IReadOnlyList<Guid> ClearingEntryIds { get; set; } = Array.Empty<Guid>();
    public DateTime? PaidAt { get; set; }
    public Guid? PaymentJournalEntryId { get; set; }
    public IReadOnlyList<PayrollSettlementLineInput> Lines { get; set; } =
        Array.Empty<PayrollSettlementLineInput>();
}

/// <summary>حالة قيد (للعكس عند إلغاء التسوية — المشكلة 2).</summary>
public sealed record PayrollSettlementEntryState(Guid EntryId, string EntryStatus, bool IsReversed);

/// <summary>صف تسوية سلفة/جزاء أُنشئ عند إغلاق القائم للتسوية النهائية — لترحيل قيد تصفيته.</summary>
public sealed record FinalSettlementClearingRow(
    Guid SettlementRowId,
    Guid BranchId,
    decimal Amount,
    Guid CreditAccountId,
    DateTime SettleDate,
    string? DocNo);

/// <summary>حفظ تسوية نهاية الخدمة في payroll_final_settlements + السطور التفصيلية.</summary>
public interface IPayrollSettlementRepository
{
    Task<Guid> SaveAsync(Guid companyId, PayrollSettlementSave model, string status,
        CancellationToken ct = default);
    /// <summary>حفظ التسوية + سطورها داخل اتصال/معاملة خارجية — ليتحد الحفظ المعتمد
    /// مع قيود الترحيل وإنهاء الخدمة في معاملة واحدة (البند 5).</summary>
    Task<Guid> SaveAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid companyId,
        PayrollSettlementSave model, string status, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollSettlementSummary>> ListAsync(Guid? employeeId,
        CancellationToken ct = default);
    Task<PayrollSettlementDetail?> GetAsync(Guid settlementId, CancellationToken ct = default);
    /// <summary>حارس التكرار: هل توجد تسوية معتمدة قائمة لهذا الموظف؟</summary>
    Task<bool> HasApprovedAsync(Guid employeeId, CancellationToken ct = default);
    /// <summary>تثبيت نتيجة الاعتماد على صف التسوية داخل المعاملة نفسها (البند 5).
    /// حارس السباق (المشكلة 10): لا يثبّت إلا إن كانت الحالة ما زالت 'calculated' —
    /// يعيد false عند 0 صفوف متأثرة فيتراجع الاعتماد المكرر كاملاً.
    /// الطفيفة 1 (0259): القائمة الكاملة لقيود التصفية تُحفظ في جدول الربط
    /// <c>payroll_final_settlement_clearing_entries</c>؛ وعمود
    /// <c>settlement_journal_id</c> الأحادي يحتفظ بالأول فقط للتوافق.</summary>
    Task<bool> ApplyApprovalAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid settlementId,
        Guid? accrualEntryId, IReadOnlyList<Guid> clearingEntryIds, Guid approvedBy, string? note,
        CancellationToken ct = default);
    /// <summary>تثبيت تفاصيل الاعتماد القابلة للتتبع والإلغاء (0258 — المشكلات 1 و4 و11):
    /// صف المطالبة، وشمول صافي الشهر، وصافي الشهر المحاكى، وحالة الموظف السابقة.</summary>
    Task RecordApprovalDetailsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid? claimAdvanceId, bool includesMonthNet, decimal netSalary,
        string? prevProfileStatus, bool? prevEmployeeActive, CancellationToken ct = default);
    /// <summary>قيود تصفية التسوية النهائية (المشكلة 2): لعكسها عند إلغاء تسوية
    /// معتمدة، مع حالة كل قيد. البحث بالمرجع الحتمي
    /// <c>PAYROLL-STL-CLR-{settlementId:N}</c> لا بمحدد المصدر — محدد المصدر
    /// مشتق حتمياً من (التسوية، الفرع) (إصلاح الطفيفة 1) فيتغير بين الفروع
    /// وبعد كل عكس، بينما المرجع ثابت لكل قيود تصفية التسوية.</summary>
    Task<IReadOnlyList<PayrollSettlementEntryState>> ListSettlementJournalEntriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid settlementId,
        CancellationToken ct = default);
    /// <summary>حالة قيد (مرحّل؟ معكوس؟) — لتخطي عكس قيد سبق عكسه عند الإلغاء.</summary>
    Task<PayrollSettlementEntryState?> GetJournalEntryStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid entryId,
        CancellationToken ct = default);
    /// <summary>إلغاء تسوية معتمدة (المشكلة 2): الحالة 'cancelled' مع بيانات الإلغاء.
    /// حارس: لا تُلغى إلا تسوية معتمدة لم تُصرف بعد — يعيد false عند 0 صفوف.</summary>
    Task<bool> CancelSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid userId, string? note, CancellationToken ct = default);
    /// <summary>فصل صفوف تصفية التسوية عن سلفها/جزاءاتها عند الإلغاء (المشكلة 2):
    /// الصفوف تبقى كسجل (بلا حذف) لكنها تكفّ عن خفض القائم — فيعود القائم حياً
    /// كما قبل الاعتماد. يعيد معرّفات سطور الجزاءات المتأثرة لاستعادة أقساطها.</summary>
    Task<IReadOnlyList<Guid>> DetachFinalSettlementClearingRowsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, IReadOnlyList<Guid> clearingEntryIds,
        CancellationToken ct = default);
    /// <summary>استعادة أقساط الجزاءات بعد فصل صفوف التصفية (المشكلة 2): يُعاد
    /// توزيع المسدَّد المتبقي (من تسويات أخرى غير المفصولة) على الأقساط بالترتيب.</summary>
    Task RestorePenaltyInstallmentsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        IReadOnlyList<Guid> sourceLineIds, CancellationToken ct = default);
    /// <summary>صف سلفة المطالبة (المشكلة 11 — للإلغاء): قيده وحالته.</summary>
    Task<(Guid? JournalEntryId, string Status)?> GetClaimAdvanceAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid advanceId,
        CancellationToken ct = default);
    /// <summary>ما حُصِّل نقداً من سلفة مطالبة (المشكلة 2): إلغاء مطالبة حُصِّل
    /// منها جزء ممنوع — لا يُعاد فتح ذمة سبق تحصيلها جزئياً بلا مسار إرجاع.</summary>
    Task<decimal> GetClaimAdvanceCollectedAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid advanceId, CancellationToken ct = default);
    /// <summary>إلغاء صف سلفة مطالبة عند إلغاء تسويتها (المشكلة 2): الحالة
    /// 'cancelled' بلا حذف، وبحارس الحالة 'posted'.</summary>
    Task<bool> CancelClaimAdvanceAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid advanceId, CancellationToken ct = default);
    /// <summary>استعادة ملف الموظف بعد إلغاء تسوية معتمدة (المشكلة 2): الحالة
    /// السابقة قبل الإنهاء مع مسح تاريخ انتهاء الخدمة (الإنهاء أُلغي).</summary>
    Task RestoreEmployeeProfileAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid employeeId, string status, CancellationToken ct = default);
    /// <summary>تثبيت صرف التسوية داخل معاملة الصرف نفسها (البند 5).</summary>
    Task MarkPaidAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid settlementId,
        DateTime paidAt, Guid paymentEntryId, CancellationToken ct = default);
}

public sealed class PayrollSettlementRepository : IPayrollSettlementRepository
{
    private readonly IDbConnectionFactory _factory;
    public PayrollSettlementRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<Guid> SaveAsync(Guid companyId, PayrollSettlementSave model, string status,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);
        var id = await SaveAsync(connection, transaction, companyId, model, status, ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    public async Task<Guid> SaveAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid companyId, PayrollSettlementSave model, string status,
        CancellationToken ct = default)
    {
        if (model.EmployeeId == Guid.Empty)
            throw new ArgumentException("Settlement requires an employee.", nameof(model));
        if (model.TerminationDate == default)
            throw new ArgumentException("Settlement requires a termination date.", nameof(model));

        var settlementId = Guid.NewGuid();

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_final_settlements
                (id, company_id, employee_id, termination_date, settlement_date, status, settlement_type,
                 total_entitlements, total_deductions, net_settlement, gratuity_amount, leave_payment,
                 tax_settlement_amount, insurance_settlement_amount, net_salary, approved_by, approved_at, approval_note,
                 created_by)
            VALUES (@Id, @CompanyId, @EmployeeId, @TerminationDate, @SettlementDate, @Status, @SettlementType,
                    @TotalEntitlements, @TotalDeductions, @NetSettlement, @GratuityAmount, @LeavePayment,
                    @TaxAmount, @InsuranceAmount, @NetSalary, @ApprovedBy,
                    CASE WHEN @Status = 'approved' THEN now() ELSE NULL END, @Note, @CreatedBy)
            """, new
        {
            Id = settlementId, CompanyId = companyId, model.EmployeeId, model.TerminationDate,
            model.SettlementDate, Status = status, model.SettlementType, model.TotalEntitlements,
            model.TotalDeductions, model.NetSettlement, model.GratuityAmount, model.LeavePayment,
            model.TaxAmount, model.InsuranceAmount, model.NetSalary, model.ApprovedBy, model.Note, model.CreatedBy
        }, tx, cancellationToken: ct));

        var sequence = 0;
        foreach (var line in model.Lines)
        {
            sequence++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_final_settlement_lines
                    (id, settlement_id, line_type, description, amount, calculation_basis, sequence_no)
                VALUES (@Id, @SettlementId, @LineType, @Description, @Amount, @CalculationBasis, @SequenceNo)
                """, new
            {
                Id = Guid.NewGuid(), SettlementId = settlementId, line.LineType,
                line.Description, line.Amount, line.CalculationBasis, SequenceNo = sequence
            }, tx, cancellationToken: ct));
        }

        return settlementId;
    }

    public async Task<PayrollSettlementDetail?> GetAsync(Guid settlementId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var detail = await connection.QuerySingleOrDefaultAsync<PayrollSettlementDetail>(
            new CommandDefinition("""
                SELECT s.id AS Id, s.employee_id AS EmployeeId,
                       COALESCE(e.name_ar, '') AS EmployeeName,
                       s.termination_date AS TerminationDate, s.settlement_date AS SettlementDate,
                       s.status AS Status, s.settlement_type AS SettlementType,
                       s.total_entitlements AS TotalEntitlements,
                       s.total_deductions AS TotalDeductions,
                       s.net_settlement AS NetSettlement,
                       s.leave_payment AS LeavePayment, s.gratuity_amount AS GratuityAmount,
                       s.net_salary AS NetSalary, s.includes_month_net AS IncludesMonthNet,
                       s.claim_advance_id AS ClaimAdvanceId,
                       s.prev_profile_status AS PrevProfileStatus,
                       s.prev_employee_active AS PrevEmployeeActive,
                       s.created_by AS CreatedBy, s.approved_by AS ApprovedBy,
                       s.journal_entry_id AS JournalEntryId,
                       s.settlement_journal_id AS SettlementJournalId,
                       s.paid_at AS PaidAt,
                       s.payment_journal_entry_id AS PaymentJournalEntryId
                FROM payroll_final_settlements s
                LEFT JOIN employees e ON e.id = s.employee_id
                WHERE s.id = @settlementId
                """, new { settlementId }, cancellationToken: ct));
        if (detail is null) return null;
        var clearingIds = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT journal_entry_id FROM payroll_final_settlement_clearing_entries
            WHERE settlement_id = @settlementId ORDER BY journal_entry_id
            """, new { settlementId }, cancellationToken: ct));
        detail.ClearingEntryIds = clearingIds.ToList();
        var lines = await connection.QueryAsync<PayrollSettlementLineInput>(
            new CommandDefinition("""
                SELECT line_type AS LineType, description AS Description,
                       amount AS Amount, calculation_basis AS CalculationBasis
                FROM payroll_final_settlement_lines
                WHERE settlement_id = @settlementId
                ORDER BY sequence_no
                """, new { settlementId }, cancellationToken: ct));
        detail.Lines = lines.ToList();
        return detail;
    }

    public async Task<bool> HasApprovedAsync(Guid employeeId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM payroll_final_settlements
                           WHERE employee_id = @employeeId AND status = 'approved')
            """, new { employeeId }, cancellationToken: ct));
    }

    public async Task<bool> ApplyApprovalAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid? accrualEntryId, IReadOnlyList<Guid> clearingEntryIds, Guid approvedBy,
        string? note, CancellationToken ct = default)
    {
        // الطفيفة 1 (0259): الأول في العمود الأحادي للتوافق، والكل في جدول الربط.
        var firstClearingEntryId = clearingEntryIds.Count > 0 ? (Guid?)clearingEntryIds[0] : null;
        var applied = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET status = 'approved', approved_by = @approvedBy, approved_at = now(),
                approval_note = @note, journal_entry_id = @accrualEntryId,
                settlement_journal_id = @firstClearingEntryId
            WHERE id = @settlementId AND status = 'calculated'
            """, new { settlementId, approvedBy, note, accrualEntryId, firstClearingEntryId },
            tx, cancellationToken: ct)) == 1;
        if (!applied) return false;
        foreach (var entryId in clearingEntryIds.Distinct())
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_final_settlement_clearing_entries
                    (settlement_id, journal_entry_id)
                VALUES (@settlementId, @entryId)
                ON CONFLICT (settlement_id, journal_entry_id) DO NOTHING
                """, new { settlementId, entryId }, tx, cancellationToken: ct));
        return true;
    }

    public async Task RecordApprovalDetailsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid? claimAdvanceId, bool includesMonthNet, decimal netSalary,
        string? prevProfileStatus, bool? prevEmployeeActive, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET claim_advance_id = @claimAdvanceId, includes_month_net = @includesMonthNet,
                net_salary = @netSalary, prev_profile_status = @prevProfileStatus,
                prev_employee_active = @prevEmployeeActive
            WHERE id = @settlementId
            """, new { settlementId, claimAdvanceId, includesMonthNet, netSalary,
                prevProfileStatus, prevEmployeeActive }, tx, cancellationToken: ct));

    public async Task<IReadOnlyList<PayrollSettlementEntryState>> ListSettlementJournalEntriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid settlementId,
        CancellationToken ct = default) =>
        (await connection.QueryAsync<PayrollSettlementEntryState>(new CommandDefinition("""
            SELECT id AS EntryId, status AS EntryStatus, is_reversed AS IsReversed
            FROM journal_entries
            WHERE source_type = 'employee_advance_settlement'
              AND reference = @reference
            ORDER BY created_at
            """, new { reference = $"PAYROLL-STL-CLR-{settlementId:N}" }, tx,
            cancellationToken: ct))).ToList();

    public async Task<PayrollSettlementEntryState?> GetJournalEntryStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid entryId,
        CancellationToken ct = default) =>
        await connection.QuerySingleOrDefaultAsync<PayrollSettlementEntryState>(new CommandDefinition("""
            SELECT id AS EntryId, status AS EntryStatus, is_reversed AS IsReversed
            FROM journal_entries WHERE id = @entryId
            """, new { entryId }, tx, cancellationToken: ct));

    public async Task<bool> CancelSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid userId, string? note, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET status = 'cancelled', cancelled_at = now(), cancelled_by = @userId,
                cancel_note = @note
            WHERE id = @settlementId AND status = 'approved' AND paid_at IS NULL
            """, new { settlementId, userId, note }, tx, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<Guid>> DetachFinalSettlementClearingRowsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, IReadOnlyList<Guid> clearingEntryIds,
        CancellationToken ct = default)
    {
        if (clearingEntryIds.Count == 0) return Array.Empty<Guid>();
        var lines = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT source_line_id FROM employee_advance_settlements
            WHERE journal_entry_id = ANY(@clearingEntryIds)
              AND origin = 'engine' AND source_line_id IS NOT NULL
            """, new { clearingEntryIds = clearingEntryIds.ToArray() }, tx,
            cancellationToken: ct))).ToList();
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advance_settlements
            SET advance_id = NULL, source_line_id = NULL
            WHERE journal_entry_id = ANY(@clearingEntryIds) AND origin = 'engine'
            """, new { clearingEntryIds = clearingEntryIds.ToArray() }, tx,
            cancellationToken: ct));
        return lines;
    }

    public async Task RestorePenaltyInstallmentsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, IReadOnlyList<Guid> sourceLineIds, CancellationToken ct = default)
    {
        foreach (var lineId in sourceLineIds.Distinct())
        {
            var penaltyId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT id FROM employee_penalties WHERE source_line_id = @lineId
                """, new { lineId }, tx, cancellationToken: ct));
            if (penaltyId is null) continue;
            var settled = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
                SELECT COALESCE(SUM(amount), 0) FROM employee_advance_settlements
                WHERE source_line_id = @lineId
                """, new { lineId }, tx, cancellationToken: ct));
            var installments = (await connection.QueryAsync<(Guid Id, decimal Amount)>(
                new CommandDefinition("""
                    SELECT id AS Id, amount AS Amount FROM employee_penalty_installments
                    WHERE penalty_id = @penaltyId AND superseded_at IS NULL
                    ORDER BY no
                    """, new { penaltyId }, tx, cancellationToken: ct))).ToList();
            var remaining = settled;
            foreach (var (id, amount) in installments)
            {
                var paid = Math.Min(Math.Max(remaining, 0), amount);
                remaining -= paid;
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE employee_penalty_installments
                    SET paid_amount = @paid,
                        status = CASE WHEN @paid >= amount - 0.005 THEN 'paid'
                                      WHEN @paid > 0 THEN 'partial' ELSE 'open' END
                    WHERE id = @id
                    """, new { id, paid }, tx, cancellationToken: ct));
            }
        }
    }

    public async Task MarkPaidAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, DateTime paidAt, Guid paymentEntryId,
        CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET paid_at = @paidAt, payment_journal_entry_id = @paymentEntryId
            WHERE id = @settlementId
            """, new { settlementId, paidAt, paymentEntryId }, tx, cancellationToken: ct));

    public async Task<(Guid? JournalEntryId, string Status)?> GetClaimAdvanceAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid advanceId,
        CancellationToken ct = default)
    {
        var row = await connection.QuerySingleOrDefaultAsync<(Guid? JournalEntryId, string Status)>(
            new CommandDefinition("""
                SELECT journal_entry_id AS JournalEntryId, status AS Status
                FROM employee_advances WHERE id = @advanceId
                """, new { advanceId }, tx, cancellationToken: ct));
        return row.Status is null ? null : row;
    }

    public async Task<decimal> GetClaimAdvanceCollectedAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid advanceId, CancellationToken ct = default) =>
        await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0) FROM employee_advance_settlements
            WHERE advance_id = @advanceId
            """, new { advanceId }, tx, cancellationToken: ct));

    public async Task<bool> CancelClaimAdvanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid advanceId, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_advances SET status = 'cancelled'
            WHERE id = @advanceId AND status = 'posted'
            """, new { advanceId }, tx, cancellationToken: ct)) == 1;

    public async Task RestoreEmployeeProfileAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid employeeId, string status, CancellationToken ct = default)
    {
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_employee_profiles
            SET status = @status, service_end_date = NULL,
                version = version + 1, updated_at = now()
            WHERE employee_id = @employeeId
            """, new { employeeId, status }, tx, cancellationToken: ct));
        if (updated == 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_employee_profiles (employee_id, status)
                VALUES (@employeeId, @status)
                """, new { employeeId, status }, tx, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollSettlementSummary>> ListAsync(Guid? employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollSettlementSummary>(new CommandDefinition("""
            SELECT s.id AS Id, s.employee_id AS EmployeeId,
                   COALESCE(e.name_ar, '') AS EmployeeName,
                   s.termination_date AS TerminationDate,
                   s.net_settlement AS NetSettlement, s.status AS Status,
                   s.settlement_type AS SettlementType, s.paid_at AS PaidAt
            FROM payroll_final_settlements s
            LEFT JOIN employees e ON e.id = s.employee_id
            WHERE (@employeeId IS NULL OR s.employee_id = @employeeId)
            ORDER BY s.created_at DESC
            LIMIT 50
            """, new { employeeId }, cancellationToken: ct));
        return rows.ToList();
    }
}
