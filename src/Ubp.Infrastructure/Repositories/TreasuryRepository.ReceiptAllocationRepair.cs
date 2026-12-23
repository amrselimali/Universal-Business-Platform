using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// إصلاح حالات تخصيص إيصال التحصيل القائمة التي تجاوز مجموع
/// تخصيصاتها (حجوزات وفواتير معاً) صافي السند: معاينة أولاً تعرض كل
/// سند بمبالغه قبل/بعد، ثم تنفيذ المختار فقط بنزول التخصيص تناسبياً
/// لسقف الصافي. سند شفت مقفول معتمد نهائياً يظهر في المعاينة غير
/// قابل للإصلاح ولا يُمسّ هو ولا لقطته. لا حذف مستند ولا قيد جديد:
/// التخصيص وحده ينزل، ثم يُعاد حساب دكتور خارجي ولقطة مراجعة معلقة
/// إن كان السند على شفت كذلك.
/// </summary>
public sealed partial class TreasuryRepository
{
    private const string ReceiptAllocationRepairWhere = """
        v.voucher_type = 'receipt' AND v.status IN ('draft', 'posted')
        AND NOT v.is_reversed AND NOT v.is_shift_settlement
        AND v.receipt_type <> 'REVERSAL'
        AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                        WHERE bs.voucher_id = v.id)
        AND (@allBranches OR v.branch_id = ANY(@branchIds))
        AND (@branchId::uuid IS NULL OR v.branch_id = @branchId::uuid)
        AND COALESCE((SELECT SUM(amount) FROM booking_payments
                      WHERE voucher_id = v.id), 0)
          + COALESCE((SELECT SUM(amount) FROM document_allocations
                      WHERE source_voucher_id = v.id), 0)
          > v.total_amount - v.fee_total + 0.005
        """;

    public async Task<IReadOnlyList<ReceiptAllocationRepairRow>>
        PreviewReceiptAllocationRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = (await connection.QueryAsync<ReceiptAllocationRepairRow>(
            new CommandDefinition($"""
                SELECT v.id AS VoucherId, COALESCE(v.doc_no, '') AS VoucherNo,
                       v.branch_id AS BranchId, br.name_ar AS BranchName,
                       COALESCE(v.party_name, '') AS CustomerName,
                       v.shift_id AS ShiftId, s.code AS ShiftCode,
                       v.total_amount AS TotalAmount, v.fee_total AS FeeTotal,
                       v.total_amount - v.fee_total AS NetAmount,
                       COALESCE((SELECT SUM(amount) FROM booking_payments
                                 WHERE voucher_id = v.id), 0)
                       + COALESCE((SELECT SUM(amount) FROM document_allocations
                                   WHERE source_voucher_id = v.id), 0)
                           AS AllocatedBefore
                FROM vouchers v
                JOIN branches br ON br.id = v.branch_id
                LEFT JOIN cashier_shifts s ON s.id = v.shift_id
                WHERE {ReceiptAllocationRepairWhere}
                ORDER BY v.created_at DESC, v.doc_no
                LIMIT 500
                """, new
            {
                branchIds = branchIds.ToArray(), allBranches, branchId
            }, cancellationToken: ct))).ToList();

        foreach (var row in rows)
        {
            row.AllocatedAfter = Math.Min(row.AllocatedBefore,
                Math.Max(row.NetAmount, 0m));
            var approved = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("""
                    SELECT EXISTS (
                        SELECT 1 FROM vouchers v
                        JOIN cashier_shifts a
                          ON (a.id = v.shift_id
                              OR (v.shift_id IS NULL AND a.branch_id = v.branch_id
                                  AND v.created_at >= a.opened_at
                                  AND a.closed_at IS NOT NULL
                                  AND v.created_at <= a.closed_at))
                        WHERE v.id = @voucherId AND a.status = 'closed'
                          AND a.review_status = 'reviewed')
                    """, new { voucherId = row.VoucherId }, cancellationToken: ct));
            row.IsEligible = !approved;
            row.ReasonCode = approved ? "approved_shift" : "eligible";
            row.Details = await ReceiptAllocationRepairDetailsAsync(connection,
                null, row, ct);
        }
        return rows;
    }

    private static async Task<List<ReceiptAllocationRepairDetail>>
        ReceiptAllocationRepairDetailsAsync(NpgsqlConnection connection,
            NpgsqlTransaction? tx, ReceiptAllocationRepairRow row,
            CancellationToken ct)
    {
        var details = (await connection.QueryAsync<ReceiptAllocationRepairDetail>(
            new CommandDefinition("""
                SELECT 'booking' AS Kind, COALESCE(b.doc_no, '') AS TargetNo,
                       bp.amount AS AmountBefore, bp.paid_at AS CreatedAt
                FROM booking_payments bp
                JOIN bookings b ON b.id = bp.booking_id
                WHERE bp.voucher_id = @voucherId
                UNION ALL
                SELECT 'invoice', COALESCE(d.doc_no, ''), a.amount, a.created_at
                FROM document_allocations a
                JOIN commercial_documents d ON d.id = a.target_document_id
                WHERE a.source_voucher_id = @voucherId
                ORDER BY CreatedAt, TargetNo
                """, new { voucherId = row.VoucherId }, tx,
                cancellationToken: ct))).ToList();
        var remaining = row.AllocatedAfter;
        for (var i = 0; i < details.Count; i++)
        {
            var amount = i == details.Count - 1
                ? remaining
                : Math.Round(row.AllocatedAfter * details[i].AmountBefore /
                             Math.Max(row.AllocatedBefore, 1m), 2,
                    MidpointRounding.AwayFromZero);
            details[i].AmountAfter = Math.Clamp(amount, 0, remaining);
            remaining -= details[i].AmountAfter;
        }
        return details;
    }

    public async Task<ReceiptAllocationRepairResult>
        ApplyReceiptAllocationRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            IReadOnlyCollection<Guid> voucherIds, Guid userId,
            CancellationToken ct = default)
    {
        var result = new ReceiptAllocationRepairResult();
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        foreach (var voucherId in voucherIds.Distinct())
        {
            var voucher = await connection.QuerySingleOrDefaultAsync<(
                Guid Id, Guid BranchId, Guid? ShiftId, decimal Net, bool Eligible)>(
                new CommandDefinition($"""
                    SELECT v.id AS Id, v.branch_id AS BranchId,
                           v.shift_id AS ShiftId,
                           v.total_amount - v.fee_total AS Net,
                           EXISTS (SELECT 1 FROM vouchers x
                                   WHERE x.id = v.id
                                     AND {ReceiptAllocationRepairWhere
                                         .Replace("v.", "x.")}) AS Eligible
                    FROM vouchers v WHERE v.id = @voucherId FOR UPDATE OF v
                    """, new
                {
                    voucherId, branchIds = branchIds.ToArray(), allBranches,
                    branchId
                }, tx, cancellationToken: ct));
            if (voucher.Id == Guid.Empty || !voucher.Eligible)
            {
                result.Exceptions++;
                continue;
            }
            try
            {
                await VoucherAllocationCap.EnsureNotInApprovedShiftAsync(connection,
                    tx, voucherId, ct);
            }
            catch
            {
                result.Exceptions++;
                continue;
            }
            var (before, after) = await VoucherAllocationCap.CapOnlyAsync(
                connection, tx, voucherId, voucher.Net, ct);
            if (after >= before)
            {
                result.Exceptions++;
                continue;
            }
            result.VouchersApplied++;
            result.AllocatedBefore += before;
            result.AllocatedAfter += after;
            if (voucher.ShiftId is { } shiftId)
            {
                await RecalculateExternalDoctorAllocationAsync(connection, tx,
                    shiftId, userId, ct);
                await CaptureReviewEditReportSnapshotAsync(connection, tx, shiftId,
                    "إصلاح تخصيص إيصال تحصيل تجاوز صافي السند", userId, ct);
            }
        }
        await tx.CommitAsync(ct);
        return result;
    }
}
