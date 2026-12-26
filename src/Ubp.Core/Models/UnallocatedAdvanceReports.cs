namespace Ubp.Core.Models;

/// <summary>
/// حصر «الدفعات المقدمة غير المخصصة» — 0362: سطر لكل سند إيداع
/// من دفتر الحركات نفسه، لا من أرصدة الأطراف التجميعية.
/// </summary>
public sealed record UnallocatedAdvanceReportFilter(
    DateOnly From, DateOnly To, IReadOnlyList<Guid>? BranchIds = null,
    string? CustomerSearch = null, string? Status = null);

public sealed record UnallocatedAdvanceReportRow(
    Guid MovementId, Guid CustomerId, string CustomerName, Guid BranchId,
    string BranchName, Guid VoucherId, string? VoucherNo, DateOnly VoucherDate,
    decimal NetAmount, decimal AllocatedAmount, decimal RefundedAmount,
    decimal RemainingAmount, string Status);

/// <summary>حركة في كشف عميلة وفرع: إيداع/استخدام/استرداد/عكس.</summary>
public sealed record UnallocatedAdvanceMovementRow(
    Guid MovementId, DateTime CreatedAt, string MovementType, string SourceKind,
    decimal Amount, string Status, string? VoucherNo, string? UserName,
    string? ShiftCode, string? BookingNo, string? ServiceName,
    string? DocumentNo, string? Notes);
