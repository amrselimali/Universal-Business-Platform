using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تعديل بيانات جلسة موظف من «تعديل بيانات الشفت» (0280) بنفس سلوك باقي المستندات:
/// المسودة تُعدَّل في مكانها ويُعاد كتابة قيدها المسودة، والمُرحَّلة تُعدَّل بقيد فرق.
/// </summary>
public sealed partial class ShiftEditRepository
{
    private sealed class SessionEditRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeName { get; set; } = "";
        public string ItemName { get; set; } = "";
        public decimal Qty { get; set; }
        public decimal Price { get; set; }
        public decimal Rate { get; set; }
        public bool IncludesTax { get; set; }
        public decimal Net { get; set; }
        public decimal Tax { get; set; }
        public decimal Total { get; set; }
        public Guid AccountId { get; set; }
        public Guid? EntryId { get; set; }
        public string? DocNo { get; set; }
    }

    private static async Task<bool> ApplyEmployeeSessionAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftLineEditInput input, Guid userId, CancellationToken ct)
    {
        var s = await connection.QuerySingleOrDefaultAsync<SessionEditRow>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, employee_id AS EmployeeId,
                   employee_name AS EmployeeName, item_name AS ItemName, quantity AS Qty,
                   unit_price AS Price, tax_rate AS Rate, price_includes_tax AS IncludesTax,
                   net_amount AS Net, tax_amount AS Tax, total_amount AS Total,
                   account_id AS AccountId, journal_entry_id AS EntryId, doc_no AS DocNo
            FROM employee_sessions WHERE id = @id FOR UPDATE
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (s is null) throw new NotFoundAppException();

        var status = s.EntryId is { } existing
            ? await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM journal_entries WHERE id = @id", new { id = existing }, tx,
                cancellationToken: ct))
            : null;
        if (status is not (null or EntryStatuses.Draft or "posted"))
            throw new ValidationAppException("validation.shift_edit_locked");
        var isPosted = status == "posted";

        var employeeId = s.EmployeeId;
        var employeeName = s.EmployeeName;
        var qty = s.Qty;
        var price = s.Price;
        switch (input.Field)
        {
            case "employee":
            {
                var employee = await connection.QuerySingleOrDefaultAsync<(Guid Id, string NameAr)>(
                    new CommandDefinition("""
                    SELECT id AS Id, name_ar AS NameAr FROM employees
                    WHERE id = @id AND is_active AND branch_id = @branch
                    """, new { id = GuidOrNull(input.NewValue), branch = s.BranchId }, tx,
                        cancellationToken: ct));
                if (employee.Id == Guid.Empty)
                    throw new ValidationAppException("validation.employee_not_found");
                employeeId = employee.Id;
                employeeName = employee.NameAr;
                break;
            }
            case "quantity":
                qty = Dec(input.NewValue);
                if (qty <= 1)
                    throw new ValidationAppException("validation.employee_session_quantity");
                break;
            case "unit_price":
                price = Dec(input.NewValue);
                if (price <= 0)
                    throw new ValidationAppException("validation.employee_session_price");
                break;
            default:
                throw new ValidationAppException("validation.review_field_not_editable");
        }

        var (net, tax, total) = EmployeeSessionRepository.Amounts(qty, price, s.Rate,
            s.IncludesTax);
        // نفس حارس الإنشاء: لا سطر بقيمة صفر في قيد اليومية (ck_journal_line_amounts).
        if (total <= 0)
            throw new ValidationAppException("validation.employee_session_amount");
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_sessions
            SET employee_id = @employeeId, employee_name = @employeeName, quantity = @qty,
                unit_price = @price, net_amount = @net, tax_amount = @tax,
                total_amount = @total, updated_by = @userId, updated_at = now()
            WHERE id = @id
            """, new { employeeId, employeeName, qty, price, net, tax, total, userId,
                id = input.DocId }, tx, cancellationToken: ct));

        if (s.EntryId is not { } entryId) return true;

        if (!isPosted)
        {
            await RewriteSessionEntryAsync(connection, tx, entryId, s, employeeId, employeeName,
                qty, net, tax, total, ct);
            return true;
        }

        // المُرحَّل: قيد فرق بالصافي والضريبة (موجب/سالب) — لا يُعدَّل القيد المُرحَّل نفسه.
        var deltaNet = Math.Round(net - s.Net, 2, MidpointRounding.AwayFromZero);
        var deltaTax = Math.Round(tax - s.Tax, 2, MidpointRounding.AwayFromZero);
        if (deltaNet == 0 && deltaTax == 0) return true;
        await PostSessionDifferenceAsync(connection, tx, s, employeeId, deltaNet, deltaTax,
            userId, ct);
        return true;
    }
}
