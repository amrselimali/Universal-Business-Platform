using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// جزء تقرير القروض والجزاءات المستحقة من PayrollReportingRepository:
/// قراءة فقط من جداول السلف والجزاءات وتسوياتها وأقساطها الحية —
/// المسدد بنفس تعريف محرك خصم الدورات حرفياً (تسويات السلفة، وللجزاء
/// التسويات على سطر مصدره)، فلا حساب موازٍ قد يختلف عن الخصم الفعلي.
/// </summary>
public sealed partial class PayrollReportingRepository
{
    public async Task<IReadOnlyList<PayrollOutstandingRow>> OutstandingDeductionsAsync(
        Guid? branchId, Guid? employeeId, DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);

        // السلف/القروض بكل حالات مستندها (الملغي والمسدد يفلترهما
        // البناء بحسب اختيار المستخدم)؛ الأقساط الحية فقط.
        var loans = await connection.QueryAsync<OutstandingRaw>(new CommandDefinition("""
            SELECT a.id AS Id, a.employee_id AS EmployeeId,
                   e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr,
                   e.manual_sort_code AS ManualSortCode,
                   a.branch_id AS BranchId, b.name_ar AS BranchName,
                   a.doc_no AS DocNo, a.doc_date AS DocDate,
                   a.status AS RawStatus, a.amount AS TotalAmount,
                   COALESCE((SELECT SUM(s.amount)
                             FROM employee_advance_settlements s
                             WHERE s.advance_id = a.id), 0) AS PaidAmount,
                   EXISTS (SELECT 1 FROM employee_advance_installments i
                           WHERE i.advance_id = a.id
                             AND i.superseded_at IS NULL) AS HasPlan,
                   (SELECT i.amount - i.paid_amount
                    FROM employee_advance_installments i
                    WHERE i.advance_id = a.id AND i.superseded_at IS NULL
                      AND i.status IN ('open', 'partial')
                    ORDER BY i.due_date, i.no LIMIT 1)
                       AS NextInstallmentRemaining,
                   (SELECT i.due_date
                    FROM employee_advance_installments i
                    WHERE i.advance_id = a.id AND i.superseded_at IS NULL
                      AND i.status IN ('open', 'partial')
                    ORDER BY i.due_date, i.no LIMIT 1)
                       AS NextInstallmentDueDate,
                   COALESCE((SELECT SUM(i.amount - i.paid_amount)
                             FROM employee_advance_installments i
                             WHERE i.advance_id = a.id
                               AND i.superseded_at IS NULL
                               AND i.status IN ('open', 'partial')
                               AND i.due_date < @asOf), 0)
                       AS OverdueInstallmentRemaining
            FROM employee_advances a
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN branches b ON b.id = a.branch_id
            WHERE (@branchId IS NULL OR a.branch_id = @branchId)
              AND (@employeeId IS NULL OR a.employee_id = @employeeId)
              AND (@canViewSenior OR NOT e.is_senior_management)
            """, new { branchId, employeeId, asOf, canViewSenior = CanViewSenior },
            cancellationToken: ct));

        // الجزاءات: بلا عمود حالة مخزَّن — الحالة مشتقة من المتبقي
        // والأقساط؛ المسدد تسويات سطر المصدر كما يخصمها المحرك.
        var penalties = await connection.QueryAsync<OutstandingRaw>(new CommandDefinition("""
            SELECT p.id AS Id, p.employee_id AS EmployeeId,
                   e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr,
                   e.manual_sort_code AS ManualSortCode,
                   p.branch_id AS BranchId, b.name_ar AS BranchName,
                   p.doc_no AS DocNo, p.doc_date AS DocDate,
                   NULL AS RawStatus, p.amount AS TotalAmount,
                   COALESCE((SELECT SUM(s.amount)
                             FROM employee_advance_settlements s
                             WHERE s.source_line_id = p.source_line_id), 0)
                       AS PaidAmount,
                   EXISTS (SELECT 1 FROM employee_penalty_installments i
                           WHERE i.penalty_id = p.id
                             AND i.superseded_at IS NULL) AS HasPlan,
                   (SELECT i.amount - i.paid_amount
                    FROM employee_penalty_installments i
                    WHERE i.penalty_id = p.id AND i.superseded_at IS NULL
                      AND i.status IN ('open', 'partial')
                    ORDER BY i.due_date, i.no LIMIT 1)
                       AS NextInstallmentRemaining,
                   (SELECT i.due_date
                    FROM employee_penalty_installments i
                    WHERE i.penalty_id = p.id AND i.superseded_at IS NULL
                      AND i.status IN ('open', 'partial')
                    ORDER BY i.due_date, i.no LIMIT 1)
                       AS NextInstallmentDueDate,
                   COALESCE((SELECT SUM(i.amount - i.paid_amount)
                             FROM employee_penalty_installments i
                             WHERE i.penalty_id = p.id
                               AND i.superseded_at IS NULL
                               AND i.status IN ('open', 'partial')
                               AND i.due_date < @asOf), 0)
                       AS OverdueInstallmentRemaining
            FROM employee_penalties p
            JOIN employees e ON e.id = p.employee_id
            LEFT JOIN branches b ON b.id = p.branch_id
            WHERE (@branchId IS NULL OR p.branch_id = @branchId)
              AND (@employeeId IS NULL OR p.employee_id = @employeeId)
              AND (@canViewSenior OR NOT e.is_senior_management)
            """, new { branchId, employeeId, asOf, canViewSenior = CanViewSenior },
            cancellationToken: ct));

        return loans.Select(r => r.ToRow(PayrollOutstandingKinds.Loan))
            .Concat(penalties.Select(r => r.ToRow(PayrollOutstandingKinds.Penalty)))
            .ToList();
    }

    private sealed class OutstandingRaw
    {
        public Guid Id { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string EmployeeNameAr { get; set; } = "";
        public string? ManualSortCode { get; set; }
        public Guid BranchId { get; set; }
        public string? BranchName { get; set; }
        public string? DocNo { get; set; }
        public DateTime DocDate { get; set; }
        public string? RawStatus { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal PaidAmount { get; set; }
        public bool HasPlan { get; set; }
        public decimal? NextInstallmentRemaining { get; set; }
        public DateTime? NextInstallmentDueDate { get; set; }
        public decimal OverdueInstallmentRemaining { get; set; }

        public PayrollOutstandingRow ToRow(string kind) => new()
        {
            Id = Id, EmployeeId = EmployeeId, EmployeeCode = EmployeeCode,
            EmployeeNameAr = EmployeeNameAr, ManualSortCode = ManualSortCode,
            BranchId = BranchId, BranchName = BranchName, Kind = kind,
            DocNo = DocNo, DocDate = DateOnly.FromDateTime(DocDate),
            RawStatus = RawStatus, TotalAmount = TotalAmount,
            PaidAmount = PaidAmount, HasPlan = HasPlan,
            NextInstallmentRemaining = NextInstallmentRemaining,
            NextInstallmentDueDate = NextInstallmentDueDate is { } due
                ? DateOnly.FromDateTime(due) : null,
            OverdueInstallmentRemaining = OverdueInstallmentRemaining
        };
    }
}
