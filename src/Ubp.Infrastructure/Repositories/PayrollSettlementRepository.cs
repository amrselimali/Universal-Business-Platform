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
    public Guid? CreatedBy { get; set; }
    public Guid? ApprovedBy { get; set; }
    public Guid? JournalEntryId { get; set; }
    public Guid? SettlementJournalId { get; set; }
    public DateTime? PaidAt { get; set; }
    public Guid? PaymentJournalEntryId { get; set; }
    public IReadOnlyList<PayrollSettlementLineInput> Lines { get; set; } =
        Array.Empty<PayrollSettlementLineInput>();
}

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
    /// <summary>تثبيت نتيجة الاعتماد على صف التسوية داخل المعاملة نفسها (البند 5).</summary>
    Task ApplyApprovalAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid settlementId,
        Guid? accrualEntryId, Guid? clearingEntryId, Guid approvedBy, string? note,
        CancellationToken ct = default);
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
                 tax_settlement_amount, insurance_settlement_amount, approved_by, approved_at, approval_note,
                 created_by)
            VALUES (@Id, @CompanyId, @EmployeeId, @TerminationDate, @SettlementDate, @Status, @SettlementType,
                    @TotalEntitlements, @TotalDeductions, @NetSettlement, @GratuityAmount, @LeavePayment,
                    @TaxAmount, @InsuranceAmount, @ApprovedBy,
                    CASE WHEN @Status = 'approved' THEN now() ELSE NULL END, @Note, @CreatedBy)
            """, new
        {
            Id = settlementId, CompanyId = companyId, model.EmployeeId, model.TerminationDate,
            model.SettlementDate, Status = status, model.SettlementType, model.TotalEntitlements,
            model.TotalDeductions, model.NetSettlement, model.GratuityAmount, model.LeavePayment,
            model.TaxAmount, model.InsuranceAmount, model.ApprovedBy, model.Note, model.CreatedBy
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

    public async Task ApplyApprovalAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, Guid? accrualEntryId, Guid? clearingEntryId, Guid approvedBy,
        string? note, CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET status = 'approved', approved_by = @approvedBy, approved_at = now(),
                approval_note = @note, journal_entry_id = @accrualEntryId,
                settlement_journal_id = @clearingEntryId
            WHERE id = @settlementId
            """, new { settlementId, approvedBy, note, accrualEntryId, clearingEntryId },
            tx, cancellationToken: ct));

    public async Task MarkPaidAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid settlementId, DateTime paidAt, Guid paymentEntryId,
        CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_final_settlements
            SET paid_at = @paidAt, payment_journal_entry_id = @paymentEntryId
            WHERE id = @settlementId
            """, new { settlementId, paidAt, paymentEntryId }, tx, cancellationToken: ct));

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
