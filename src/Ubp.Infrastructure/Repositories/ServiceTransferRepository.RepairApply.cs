using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تطبيق إصلاح تحويل قديم وعكس تحويل مرحّل غير مستخدم — 0315.</summary>
public sealed partial class ServiceTransferRepository
{
    private async Task ApplyRepairCandidateAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, RepairCandidate candidate, Guid userId, CancellationToken ct)
    {
        var head = candidate.Head;
        if (head.TargetBookingId is null)
        {
            // مسودة قديمة لم تُنقل كمياتها: التطبيق ينشئ حجز المستلمة والتخصيص.
            var bookingId = await ApplyQuantitiesCoreAsync(connection, tx, head.Id, userId, ct);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE service_transfer_paid_allocations a
                SET is_repair = true, repaired_at = now(), repaired_by = @userId,
                    repair_note = 'إصلاح تحويل قديم بلا تخصيص رصيد مدفوع'
                FROM service_transfer_lines l
                WHERE a.transfer_line_id = l.id AND l.transfer_id = @transferId
                """, new { userId, transferId = head.Id }, tx, cancellationToken: ct));
            head.TargetBookingId = bookingId;
            return;
        }

        var targetBookingId = head.TargetBookingId.Value;
        Guid? correctionEntryId = null;
        if (head.Status == ServiceTransferStatuses.Posted && candidate.Value > 0 &&
            head.JournalEntryId is { } oldEntryId)
        {
            if (head.JournalStatus == "draft")
            {
                // إلغاء القيد الخاطئ قبل اعتماده وإنشاء الصحيح على الشفت نفسه.
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE journal_entries SET status = 'cancelled'
                    WHERE id = @oldEntryId AND status = 'draft'
                    """, new { oldEntryId }, tx, cancellationToken: ct));
                correctionEntryId = await PostTransferEntryAsync(connection, tx, head.BranchId,
                    head.DocDate, head.DocNo ?? head.Id.ToString("N")[..8],
                    head.FromCustomerId, head.ToCustomerId, candidate.Value, head.Id,
                    userId, ct, deferShiftId: head.JournalShiftId,
                    descriptionOverride: $"تصحيح نقل رصيد مدفوع {head.DocNo}");
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE service_transfers SET journal_entry_id = @correctionEntryId " +
                    "WHERE id = @transferId",
                    new { correctionEntryId, transferId = head.Id }, tx,
                    cancellationToken: ct));
            }
            else
            {
                correctionEntryId = await PostRepairCorrectionAsync(connection, tx,
                    candidate, userId, ct);
            }
        }

        foreach (var line in candidate.Lines)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE service_transfer_lines
                SET target_booking_line_id = @MatchedTargetLineId, amount = @Value,
                    net_amount = @Net, tax_amount = @Tax, paid_amount = @Value,
                    cash_paid_amount = @Cash
                WHERE id = @Id
                """, line, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO service_transfer_paid_allocations
                    (transfer_line_id, source_booking_id, target_booking_id,
                     source_booking_line_id, target_booking_line_id, transfer_value,
                     paid_amount, cash_paid_amount, is_repair, repaired_at, repaired_by,
                     original_journal_entry_id, correction_journal_entry_id, repair_note,
                     created_by)
                VALUES (@Id, @SourceBookingId, @targetBookingId, @FromBookingLineId,
                        @MatchedTargetLineId, @Value, @Value, @Cash, true, now(), @userId,
                        @originalEntryId, @correctionEntryId,
                        'إصلاح تحويل قديم بلا تخصيص رصيد مدفوع', @userId)
                """, new
            {
                line.Id, line.SourceBookingId, targetBookingId, line.FromBookingLineId,
                line.MatchedTargetLineId, line.Value, line.Cash, userId,
                originalEntryId = head.JournalEntryId, correctionEntryId
            }, tx, cancellationToken: ct));
        }

        var expiresAt = candidate.Lines.Where(l => l.SourceExpiresAt is not null)
            .Select(l => l.SourceExpiresAt).Min();
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET expires_at = COALESCE(expires_at, @expiresAt)
            WHERE id = @targetBookingId;
            UPDATE service_transfers SET total_amount = @value WHERE id = @transferId
            """, new { expiresAt, targetBookingId, value = candidate.Value, transferId = head.Id },
            tx, cancellationToken: ct));
    }

    /// <summary>
    /// قيد تصحيح لتحويل قيدُه مرحّل: عكس قيد الذمم القديم وإثبات نقل دفعات
    /// العملاء المقدمة، مع بقاء القيد القديم وربط التصحيح به في التخصيص.
    /// </summary>
    private static async Task<Guid> PostRepairCorrectionAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, RepairCandidate candidate, Guid userId, CancellationToken ct)
    {
        var head = candidate.Head;
        var receivable = await AccountAsync(connection, tx, PostingKeys.CustomerReceivable, ct);
        var advances = await AccountAsync(connection, tx, PostingKeys.CustomerAdvances, ct);
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        var date = DateTime.Today;
        var description = $"تصحيح تحويل رصيد مدفوع {head.DocNo}";
        var total = head.TotalAmount + candidate.Value;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'service_transfer_correction', @transferId, @total, @total, @userId)
            """, new
        {
            entryId, journalId, branchId = head.BranchId, date, docNo = head.DocNo,
            description, transferId = head.Id, total, userId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, customer_id,
                 branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @receivable, @description, @oldAmount, 0,
                    @fromCustomer, @branchId, @date),
                   (@id2, @entryId, 2, @receivable, @description, 0, @oldAmount,
                    @toCustomer, @branchId, @date),
                   (@id3, @entryId, 3, @advances, @description, @value, 0,
                    @fromCustomer, @branchId, @date),
                   (@id4, @entryId, 4, @advances, @description, 0, @value,
                    @toCustomer, @branchId, @date)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
            id3 = Guid.CreateVersion7(), id4 = Guid.CreateVersion7(), entryId,
            receivable, advances, description, oldAmount = head.TotalAmount,
            value = candidate.Value, fromCustomer = head.FromCustomerId,
            toCustomer = head.ToCustomerId, branchId = head.BranchId, date
        }, tx, cancellationToken: ct));
        // أثناء شفت مفتوح يبقى التصحيح مسودة مرتبطة به ويُرحل باعتماد المراجعة.
        if (!await ShiftPostingGate.TryDeferAsync(connection, tx, head.BranchId, entryId, ct))
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
                cancellationToken: ct));
        return entryId;
    }

    private static async Task<Guid> AccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
            new { key }, tx, cancellationToken: ct)) is { } id && id != Guid.Empty
            ? id
            : throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = "pos" });

    public async Task<IReadOnlyList<ServiceTransferRepairRow>> ListPostedForReversalAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var heads = (await connection.QueryAsync<RepairHead>(new CommandDefinition("""
            SELECT st.id AS Id, st.branch_id AS BranchId, br.name_ar AS BranchName,
                   st.doc_no AS DocNo,
                   st.doc_date AS DocDate, st.from_customer_id AS FromCustomerId,
                   fc.name_ar AS FromCustomerName, st.to_customer_id AS ToCustomerId,
                   tc.name_ar AS ToCustomerName, st.status AS Status,
                   st.total_amount AS TotalAmount, st.journal_entry_id AS JournalEntryId,
                   je.status AS JournalStatus, je.shift_id AS JournalShiftId,
                   st.target_booking_id AS TargetBookingId, tb.doc_no AS TargetBookingNo
            FROM service_transfers st
            JOIN branches br ON br.id = st.branch_id
            JOIN customers fc ON fc.id = st.from_customer_id
            JOIN customers tc ON tc.id = st.to_customer_id
            LEFT JOIN journal_entries je ON je.id = st.journal_entry_id
            LEFT JOIN bookings tb ON tb.id = st.target_booking_id
            WHERE (@allBranches OR st.branch_id = ANY(@branchIds)) AND st.status = 'posted'
            ORDER BY st.created_at DESC
            LIMIT 200
            """, new { branchIds = branchIds.ToArray(), allBranches },
            cancellationToken: ct))).ToList();
        var rows = new List<ServiceTransferRepairRow>();
        foreach (var head in heads)
        {
            var paid = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
                SELECT COALESCE(SUM(a.paid_amount), 0)
                FROM service_transfer_paid_allocations a
                JOIN service_transfer_lines l ON l.id = a.transfer_line_id
                WHERE l.transfer_id = @id AND a.status = 'active'
                """, new { id = head.Id }, cancellationToken: ct));
            var block = head.TargetBookingId is { } target
                ? await TargetUsageBlockAsync(connection, null, target, false, ct)
                : "target_missing";
            rows.Add(new ServiceTransferRepairRow
            {
                TransferId = head.Id, DocNo = head.DocNo, DocDate = head.DocDate,
                BranchId = head.BranchId, BranchName = head.BranchName,
                FromCustomerName = head.FromCustomerName,
                ToCustomerName = head.ToCustomerName, TargetBookingNo = head.TargetBookingNo,
                Status = head.Status, JournalStatus = head.JournalStatus,
                TransferValue = paid, IsEligible = block is null,
                ReasonCode = block ?? "eligible_posted_journal"
            });
        }
        return rows;
    }

}
