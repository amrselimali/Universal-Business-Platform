using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// إصلاح تحويلات خدمات قديمة بلا تخصيص رصيد مدفوع — 0315.
/// معاينة أولاً، ثم تطبيق المختار بعد إعادة التحقق؛ الاستثناءات لا تُصلح تلقائياً
/// ولا يُحذف أي مستند أو قيد قديم.
/// </summary>
public sealed partial class ServiceTransferRepository
{
    private sealed class RepairHead
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public string? BranchName { get; set; }
        public string? DocNo { get; set; }
        public DateTime DocDate { get; set; }
        public Guid FromCustomerId { get; set; }
        public string? FromCustomerName { get; set; }
        public Guid ToCustomerId { get; set; }
        public string? ToCustomerName { get; set; }
        public string Status { get; set; } = "";
        public decimal TotalAmount { get; set; }
        public Guid? JournalEntryId { get; set; }
        public string? JournalStatus { get; set; }
        public Guid? JournalShiftId { get; set; }
        public Guid? TargetBookingId { get; set; }
        public string? TargetBookingNo { get; set; }
    }

    private sealed class RepairLine
    {
        public Guid Id { get; set; }
        public int LineNo { get; set; }
        public Guid FromBookingLineId { get; set; }
        public Guid? TargetBookingLineId { get; set; }
        public Guid ItemId { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Amount { get; set; }
        public Guid SourceBookingId { get; set; }
        public Guid SourceCustomerId { get; set; }
        public Guid SourceBranchId { get; set; }
        public decimal SourceQuantity { get; set; }
        public decimal SourceNet { get; set; }
        public decimal SourceTax { get; set; }
        public decimal SourceTotal { get; set; }
        public DateTimeOffset? SourceExpiresAt { get; set; }
        public Guid? MatchedTargetLineId { get; set; }
        public Guid? MatchedTargetItemId { get; set; }
        public decimal? MatchedTargetQty { get; set; }
        public decimal? MatchedTargetPrice { get; set; }
        public decimal? MatchedTargetTotal { get; set; }
        public bool HasAllocation { get; set; }
        public decimal Value { get; set; }
        public decimal Net { get; set; }
        public decimal Tax { get; set; }
        public decimal Cash { get; set; }
    }

    private sealed class RepairCandidate
    {
        public RepairHead Head { get; set; } = default!;
        public List<RepairLine> Lines { get; set; } = new();
        public decimal Value { get; set; }
        public decimal Available { get; set; }
        public bool Eligible { get; set; }
        public string Reason { get; set; } = "";
    }

    public async Task<IReadOnlyList<ServiceTransferRepairRow>> PreviewRepairAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var candidates = await LoadRepairCandidatesAsync(connection, null, branchIds,
            allBranches, null, ct);
        return candidates.Select(ToRepairRow).ToList();
    }

    public async Task<ServiceTransferRepairResult> ApplyRepairAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches,
        IReadOnlyCollection<Guid> transferIds, Guid userId, CancellationToken ct = default)
    {
        if (transferIds.Count == 0)
            throw new ValidationAppException("validation.required_fields");
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // تحميل الكل بترتيب الإنشاء حتى لا يستهلك اختيار لاحق رصيد تحويل أقدم
        // مؤهل لم يُختر، ثم تطبيق المختار فقط.
        var all = await LoadRepairCandidatesAsync(connection, tx, branchIds, allBranches, null, ct);
        var selectedIds = transferIds.Distinct().ToHashSet();
        var candidates = all.Where(c => selectedIds.Contains(c.Head.Id)).ToList();
        var selectedSources = candidates.SelectMany(c => c.Lines)
            .Select(l => l.SourceBookingId).ToHashSet();
        var skippedEarlier = all.TakeWhile(c => !selectedIds.Contains(c.Head.Id))
            .Concat(all.Where((c, i) => !selectedIds.Contains(c.Head.Id) && c.Eligible &&
                candidates.Any(sel => all.IndexOf(sel) > i)))
            .Any(c => c.Eligible && c.Lines.Any(l => selectedSources.Contains(l.SourceBookingId)));
        if (candidates.Count != selectedIds.Count || candidates.Any(c => !c.Eligible) ||
            skippedEarlier)
            throw new ValidationAppException("validation.transfer_repair_stale");

        var result = new ServiceTransferRepairResult();
        foreach (var candidate in candidates)
        {
            await ApplyRepairCandidateAsync(connection, tx, candidate, userId, ct);
            result.RepairedTransfers++;
            result.RepairedAmount += candidate.Value;
        }
        await tx.CommitAsync(ct);
        return result;
    }

    private static ServiceTransferRepairRow ToRepairRow(RepairCandidate c) => new()
    {
        TransferId = c.Head.Id, DocNo = c.Head.DocNo, DocDate = c.Head.DocDate,
        BranchId = c.Head.BranchId, BranchName = c.Head.BranchName,
        FromCustomerName = c.Head.FromCustomerName,
        ToCustomerName = c.Head.ToCustomerName, TargetBookingNo = c.Head.TargetBookingNo,
        Status = c.Head.Status, JournalStatus = c.Head.JournalStatus,
        TransferValue = c.Value, AvailablePaidAmount = c.Available,
        IsEligible = c.Eligible, ReasonCode = c.Reason
    };

    private async Task<List<RepairCandidate>> LoadRepairCandidatesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx,
        IReadOnlyCollection<Guid> branchIds, bool allBranches,
        Guid[]? onlyIds, CancellationToken ct)
    {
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
            WHERE (@allBranches OR st.branch_id = ANY(@branchIds))
              AND st.status IN ('draft', 'posted')
              AND (@onlyIds::uuid[] IS NULL OR st.id = ANY(@onlyIds))
              AND EXISTS (SELECT 1 FROM service_transfer_lines l
                          LEFT JOIN service_transfer_paid_allocations a
                                 ON a.transfer_line_id = l.id AND a.status = 'active'
                          WHERE l.transfer_id = st.id AND a.id IS NULL)
            ORDER BY st.created_at, st.id
            """, new { branchIds = branchIds.ToArray(), allBranches, onlyIds }, tx,
            cancellationToken: ct))).ToList();

        var simulated = new Dictionary<Guid, PaidBalance>();
        var candidates = new List<RepairCandidate>();
        foreach (var head in heads)
        {
            if (tx is not null)
                await connection.ExecuteAsync(new CommandDefinition(
                    "SELECT id FROM service_transfers WHERE id = @id FOR UPDATE",
                    new { id = head.Id }, tx, cancellationToken: ct));
            var candidate = new RepairCandidate { Head = head };
            candidate.Lines = await LoadRepairLinesAsync(connection, tx, head, ct);
            await ClassifyRepairAsync(connection, tx, candidate, simulated, ct);
            candidates.Add(candidate);
        }
        return candidates;
    }

    private static async Task<List<RepairLine>> LoadRepairLinesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, RepairHead head,
        CancellationToken ct) =>
        (await connection.QueryAsync<RepairLine>(new CommandDefinition("""
            SELECT l.id AS Id, l.line_no AS LineNo,
                   l.from_booking_line_id AS FromBookingLineId,
                   l.target_booking_line_id AS TargetBookingLineId,
                   l.item_id AS ItemId, l.quantity AS Quantity,
                   l.unit_price AS UnitPrice, l.amount AS Amount,
                   b.id AS SourceBookingId, b.customer_id AS SourceCustomerId,
                   b.branch_id AS SourceBranchId, bl.quantity AS SourceQuantity,
                   bl.net_amount AS SourceNet, bl.tax_amount AS SourceTax,
                   bl.total_amount AS SourceTotal, b.expires_at AS SourceExpiresAt,
                   dest.id AS MatchedTargetLineId, dest.item_id AS MatchedTargetItemId,
                   dest.quantity AS MatchedTargetQty,
                   dest.unit_price AS MatchedTargetPrice,
                   dest.total_amount AS MatchedTargetTotal,
                   a.id IS NOT NULL AS HasAllocation
            FROM service_transfer_lines l
            JOIN booking_lines bl ON bl.id = l.from_booking_line_id
            JOIN bookings b ON b.id = bl.booking_id
            LEFT JOIN booking_lines dest
                   ON dest.id = COALESCE(l.target_booking_line_id,
                        (SELECT d.id FROM booking_lines d
                         WHERE d.booking_id = @targetBookingId AND d.line_no = l.line_no))
            LEFT JOIN service_transfer_paid_allocations a
                   ON a.transfer_line_id = l.id AND a.status = 'active'
            WHERE l.transfer_id = @transferId
            ORDER BY l.line_no
            """, new { transferId = head.Id, targetBookingId = head.TargetBookingId },
            tx, cancellationToken: ct))).ToList();

    private async Task ClassifyRepairAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, RepairCandidate candidate,
        Dictionary<Guid, PaidBalance> simulated, CancellationToken ct)
    {
        var head = candidate.Head;
        foreach (var line in candidate.Lines)
        {
            var v = ProportionalValue(line.Quantity, line.SourceQuantity, line.SourceTotal,
                line.SourceNet, line.SourceTax);
            line.Value = v.Value; line.Net = v.Net; line.Tax = v.Tax;
        }
        candidate.Value = candidate.Lines.Sum(l => l.Value);

        string? block = null;
        if (candidate.Lines.Count == 0 || candidate.Lines.Any(l => l.HasAllocation))
            block = "already_allocated";
        else if (candidate.Lines.Any(l => l.SourceCustomerId != head.FromCustomerId ||
                                          l.SourceBranchId != head.BranchId))
            block = "target_missing";
        else if (head.TargetBookingId is not null && candidate.Lines.Any(l =>
                     l.MatchedTargetLineId is null || l.MatchedTargetItemId != l.ItemId ||
                     l.MatchedTargetQty != l.Quantity ||
                     l.MatchedTargetPrice != l.UnitPrice))
            block = "target_missing";
        else if (head.TargetBookingId is not null && Math.Abs(
                     candidate.Lines.Sum(l => l.MatchedTargetTotal ?? 0) - candidate.Value) > 0.01m)
            block = "value_mismatch";
        else if (head.TargetBookingId is { } target &&
                 await TargetUsageBlockAsync(connection, tx, target, true, ct) is { } usage)
            block = usage;

        // الرصيد المتاح بمحاكاة ترتيب الإنشاء حتى لا يُستخدم الرصيد نفسه مرتين.
        var availableTotal = 0m;
        foreach (var group in candidate.Lines.GroupBy(l => l.SourceBookingId))
        {
            if (!simulated.TryGetValue(group.Key, out var balance))
            {
                if (tx is not null)
                    await connection.ExecuteAsync(new CommandDefinition(
                        "SELECT id FROM bookings WHERE id = @id FOR UPDATE",
                        new { id = group.Key }, tx, cancellationToken: ct));
                balance = await AvailablePaidAsync(connection, tx, group.Key, ct);
                simulated[group.Key] = balance;
            }
            availableTotal += balance.Total;
            if (block is null && group.Sum(l => l.Value) > balance.Total + 0.005m)
                block = "source_unpaid";
        }
        candidate.Available = availableTotal;

        if (block is null && head.Status == ServiceTransferStatuses.Posted &&
            Math.Abs(head.TotalAmount - candidate.Value) > 0.01m)
            block = "value_mismatch";
        if (block is null)
            block = await JournalBlockAsync(connection, tx, candidate, ct);

        candidate.Eligible = block is null;
        candidate.Reason = block ?? (candidate.Value == 0 ? "eligible_gift"
            : head.Status == ServiceTransferStatuses.Draft ? "eligible_draft"
            : head.JournalStatus == "draft" ? "eligible_draft_journal"
            : "eligible_posted_journal");

        // كل تحويل قديم استهلك كمية من المصدر، فيحجز قيمته من محاكاة الرصيد
        // حتى لو كان استثناءً، حتى لا يعيد تحويل لاحق استخدام الرصيد نفسه.
        foreach (var group in candidate.Lines.GroupBy(l => l.SourceBookingId))
        {
            var balance = simulated[group.Key];
            var value = group.Where(l => !l.HasAllocation).Sum(l => l.Value);
            var cashLeft = balance.Cash;
            foreach (var line in group.Where(l => !l.HasAllocation))
            {
                line.Cash = Math.Min(line.Value, cashLeft);
                cashLeft -= line.Cash;
            }
            simulated[group.Key] = new PaidBalance(
                Math.Max(balance.Total - value, 0), Math.Max(cashLeft, 0));
        }
    }

}
