using System.Globalization;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    private static decimal Dec(string? v) =>
        decimal.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private static Guid? GuidOrNull(string? v) => Guid.TryParse(v, out var g) ? g : null;

    /// <summary>يسمح بالتعديل أثناء الشفت المفتوحة أو أثناء انتظار المراجعة فقط (مسودات).</summary>
    public async Task<ShiftEditOutcome> ApplyAsync(ShiftLineEditInput input, Guid userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.EntityType) || string.IsNullOrWhiteSpace(input.Field))
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // استثناء حارس السند المرحّل داخل معاملة تعديل بيانات الشفت فقط — 0349.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('app.shift_edit', 'on', true)", transaction: tx,
            cancellationToken: ct));
        var s = await LoadShiftAsync(connection, input.ShiftId, tx, ct, forUpdate: true);
        // تعديل خدمة منفذة يعمل بصلاحية مستقلة ولا يشترط أن يكون الشفت مفتوحًا أو الخدمة مسودة.
        if (input.EntityType != "booking_execution" &&
            s.Status != ShiftStatuses.Open && s.ReviewStatus != ShiftReviewStatuses.Pending)
            throw new ValidationAppException("validation.shift_edit_locked");


        string? auditOldCustomer = null, auditNewCustomer = null;
        if (input.EntityType == "booking_execution" && input.Field == "customer")
        {
            auditOldCustomer = await connection.ExecuteScalarAsync<string?>(
                new CommandDefinition("""
                SELECT c.name_ar FROM booking_executions be
                JOIN bookings b ON b.id = be.booking_id
                JOIN customers c ON c.id = b.customer_id WHERE be.id = @id
                """, new { id = input.DocId }, tx, cancellationToken: ct));
            auditNewCustomer = Guid.TryParse(input.NewValue, out var newCustomerId)
                ? await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT name_ar FROM customers WHERE id = @id",
                    new { id = newCustomerId }, tx, cancellationToken: ct))
                : null;
        }

        var applied = input.EntityType switch
        {
            "voucher" => await ApplyVoucherAsync(connection, tx, input, userId,
                s.Status == ShiftStatuses.Open, ct),
            "operating_expense" => await ApplyExpenseAsync(connection, tx, input, userId, ct),
            "employee_advance" => await ApplyEmployeeAdvanceAsync(connection, tx, input, userId, ct),
            "cash_handover" => await ApplyCashHandoverAsync(connection, tx, input, userId, ct),
            "clearing_settlement" => await ApplyClearingSettlementAsync(connection, tx, input,
                userId, ct),
            "commercial_document" => await ApplyCommercialAsync(connection, tx, input, ct),
            "booking" => await ApplyBookingAsync(connection, tx, input, ct),
            "booking_execution" => await ApplyExecutionAsync(connection, tx, input, userId, ct),
            "service_transfer" => await ApplyTransferAsync(connection, tx, input, ct),
            "employee_session" => await ApplyEmployeeSessionAsync(connection, tx, input, userId,
                ct),
            _ => throw new ValidationAppException("validation.review_field_not_editable")
        };
        if (applied)
        {
            // أي تعديل يمس تنفيذ/حجز شفت دكتور خارجي يعيد حساب تخصيصه
            // وإغلاق حصته قبل تجديد لقطة المراجعة.
            await _treasury.RecalculateExternalDoctorAllocationAsync(connection, tx,
                input.ShiftId, userId, ct);
            await RefreshReportSnapshotAsync(connection, tx, input.ShiftId,
                input.EntityType, $"تعديل ({input.Field})", userId, ct);
        }
        await tx.CommitAsync(ct);
        return new ShiftEditOutcome
        {
            Applied = applied,
            AuditOldCustomer = auditOldCustomer,
            AuditNewCustomer = auditNewCustomer
        };
    }

    private async Task<bool> ApplyVoucherAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftLineEditInput input, Guid userId, bool shiftOpen,
        CancellationToken ct)
    {
        var doc = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId, string Status,
            Guid TreasuryId, string VoucherType, string? PartyType, Guid? PartyId, string? DocNo,
            decimal TotalAmount, decimal FeeTotal, decimal ProviderFeeTotal,
            string? ShiftReviewStatus, Guid? ShiftId, Guid? ToTreasuryId)>(
            new CommandDefinition("""
            SELECT v.id AS Id, v.branch_id AS BranchId, v.status AS Status,
                   v.treasury_id AS TreasuryId, v.voucher_type AS VoucherType,
                   v.party_type::text AS PartyType, v.party_id AS PartyId, v.doc_no AS DocNo,
                   v.total_amount AS TotalAmount, v.fee_total AS FeeTotal,
                   v.provider_fee_total AS ProviderFeeTotal,
                   (SELECT s.review_status FROM cashier_shifts s
                    WHERE s.id = v.shift_id) AS ShiftReviewStatus,
                   v.shift_id AS ShiftId, v.to_treasury_id AS ToTreasuryId
            FROM vouchers v WHERE v.id = @id FOR UPDATE
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (doc.Id == Guid.Empty) throw new NotFoundAppException();
        // شفت مقفول معتمد نهائياً: لا تعديل على سنده ولا مساس بلقطته.
        await VoucherAllocationCap.EnsureNotInApprovedShiftAsync(connection, tx,
            input.DocId, ct);
        var isPosted = doc.Status == "posted";
        if (doc.Status is not ("draft" or "posted"))
            throw new ValidationAppException("validation.shift_edit_locked");

        var newTreasuryId = doc.TreasuryId;
        if (input.Field == "treasury")
        {
            if (isPosted) throw new ValidationAppException("validation.shift_edit_locked");
            var treasury = GuidOrNull(input.NewValue)
                ?? throw new ValidationAppException("validation.required_fields");
            newTreasuryId = treasury;
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE vouchers SET treasury_id = @treasury WHERE id = @id",
                new { treasury, id = input.DocId }, tx, cancellationToken: ct));
            // تغيير الخزينة يعيد احتساب العمولتين بنسب الخزينة الجديدة،
            // وتنتقل سطور السند لطريقتها الافتراضية.
            await RecalculateVoucherFeesAsync(connection, tx, input.DocId, treasury,
                new VoucherFeeState(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal),
                moveToTreasuryMethod: true, ct);
        }
        else if (input.Field == "amount" && input.LineId is { } lineId)
        {
            var oldAmount = await connection.ExecuteScalarAsync<decimal?>(new CommandDefinition(
                "SELECT amount FROM voucher_lines WHERE id = @id AND voucher_id = @doc",
                new { id = lineId, doc = input.DocId }, tx, cancellationToken: ct))
                ?? throw new ValidationAppException("validation.required_fields");
            var amount = Dec(input.NewValue);
            if (amount <= 0) throw new ValidationAppException("validation.amount_invalid");
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE voucher_lines SET amount = @amount WHERE id = @id AND voucher_id = @doc",
                new { amount, id = lineId, doc = input.DocId }, tx, cancellationToken: ct));

            // إعادة احتساب العمولتين على المبلغ الجديد بنسب الخزينة الحالية.
            var recalculated = await RecalculateVoucherFeesAsync(connection, tx, input.DocId,
                doc.TreasuryId,
                new VoucherFeeState(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal),
                moveToTreasuryMethod: false, ct);

            if (isPosted)
            {
                // قيد الفرق بصافي التحصيل: فرق المبلغ ناقص فرق عمولة العميلة،
                // لأن قيد التحصيل الأصلي على الخزينة/الدفعات كان بالصافي.
                // العمولتان المجمّعتان عند اعتماد المراجعة تُرحَّلان بالقيم
                // الجديدة، فلا قيد فرق منفصل لهما قبل الاعتماد حتى لا يتكررا؛
                // وإن كان شفت السند معتمدًا أصلًا فقيودهما رُحّلت، فيُقيَّد
                // فرقهما هنا.
                var delta = recalculated is { } current
                    ? (current.Total - current.Fee) - (doc.TotalAmount - doc.FeeTotal)
                    : amount - oldAmount;
                var treasuryAcct = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                    "SELECT account_id FROM treasuries WHERE id = @id", new { id = doc.TreasuryId },
                    tx, cancellationToken: ct));
                var isReceipt = doc.VoucherType == VoucherTypes.Receipt;
                var advances = await NeedAccAsync(connection, tx,
                    isReceipt ? PostingKeys.CustomerAdvances : PostingKeys.SupplierAdvances, ct);
                Guid? customerId = isReceipt && doc.PartyType == "C" ? doc.PartyId : null;
                Guid? supplierId = !isReceipt && doc.PartyType == "S" ? doc.PartyId : null;
                if (delta != 0)
                {
                    var docNo = doc.DocNo ?? input.DocId.ToString("N")[..8];
                    var amt = Math.Abs(delta);
                    if (isReceipt)
                    {
                        if (delta > 0)
                            await PostDifferenceAsync(connection, tx, doc.BranchId, docNo,
                                treasuryAcct, null, null, advances, customerId, null, amt,
                                input.DocId, userId, ct);
                        else
                            await PostDifferenceAsync(connection, tx, doc.BranchId, docNo,
                                advances, customerId, null, treasuryAcct, null, null, amt,
                                input.DocId, userId, ct);
                    }
                    else
                    {
                        if (delta > 0)
                            await PostDifferenceAsync(connection, tx, doc.BranchId, docNo,
                                advances, null, supplierId, treasuryAcct, null, null, amt,
                                input.DocId, userId, ct);
                        else
                            await PostDifferenceAsync(connection, tx, doc.BranchId, docNo,
                                treasuryAcct, null, null, advances, null, supplierId, amt,
                                input.DocId, userId, ct);
                    }
                }
                if (recalculated is { } fees &&
                    doc.ShiftReviewStatus == ShiftReviewStatuses.Reviewed)
                    await PostVoucherFeeDifferencesAsync(connection, tx, doc.BranchId,
                        doc.DocNo ?? input.DocId.ToString("N")[..8], doc.TreasuryId,
                        new VoucherFeeState(doc.TotalAmount, doc.FeeTotal,
                            doc.ProviderFeeTotal), fees, input.DocId, userId, ct);
            }
        }
        else throw new ValidationAppException("validation.review_field_not_editable");

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET total_amount = COALESCE(
                (SELECT SUM(amount) FROM voucher_lines WHERE voucher_id = @id), 0)
            WHERE id = @id
            """, new { id = input.DocId }, tx, cancellationToken: ct));

        // حارس الخزينة عند التعديل داخل شفت مفتوح: نقص الوارد أو زيادة
        // الصادر بأكثر من متاح الخزينة قبل التعديل يرفض التعديل كله.
        // أثناء المراجعة النقد معدود والفرق يُعاد حسابه عند الاعتماد،
        // فلا حارس على خزينة الشفت التالي.
        if (shiftOpen)
        {
            var current = await connection.QuerySingleAsync<(decimal Total, decimal Fee,
                decimal ProviderFee)>(new CommandDefinition("""
                SELECT total_amount AS Total, fee_total AS Fee,
                       provider_fee_total AS ProviderFee
                FROM vouchers WHERE id = @id
                """, new { id = input.DocId }, tx, cancellationToken: ct));
            decimal Effect(decimal total, decimal fee, decimal providerFee, bool to) =>
                doc.VoucherType switch
                {
                    VoucherTypes.Receipt => total - providerFee,
                    VoucherTypes.Transfer => to ? total : -(total + fee),
                    _ => -total
                };
            var oldEffect = Effect(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal,
                false);
            var newEffect = Effect(current.Total, current.Fee, current.ProviderFee,
                false);
            if (newTreasuryId == doc.TreasuryId)
                await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                    connection, tx, doc.TreasuryId, doc.BranchId,
                    oldEffect - newEffect, ct);
            else
            {
                await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                    connection, tx, doc.TreasuryId, doc.BranchId, oldEffect, ct);
                await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                    connection, tx, newTreasuryId, doc.BranchId, -newEffect, ct);
            }
            if (doc.ToTreasuryId is { } toTreasuryId)
                await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                    connection, tx, toTreasuryId, doc.BranchId,
                    Effect(doc.TotalAmount, doc.FeeTotal, doc.ProviderFeeTotal, true) -
                    Effect(current.Total, current.Fee, current.ProviderFee, true), ct);
        }

        // إيصال شفت دكتور خارجي: تخصيصه وإغلاق حصته يُعاد حسابهما على
        // الرقم المعدَّل قبل تجديد لقطة المراجعة.
        await _treasury.RecalculateExternalDoctorAllocationAsync(connection, tx,
            input.ShiftId, userId, ct);
        if (doc.ShiftId is { } voucherShiftId && voucherShiftId != input.ShiftId)
            await _treasury.RecalculateExternalDoctorAllocationAsync(connection, tx,
                voucherShiftId, userId, ct);
        return true;
    }

    private static async Task<bool> ApplyExpenseAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftLineEditInput input, Guid userId, CancellationToken ct)
    {
        var doc = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid BranchId, string Status,
            Guid? TreasuryId, Guid? SupplierId, string? DocNo)>(new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, status AS Status, treasury_id AS TreasuryId,
                   supplier_id AS SupplierId, doc_no AS DocNo
            FROM operating_expenses WHERE id = @id FOR UPDATE
            """, new { id = input.DocId }, tx, cancellationToken: ct));
        if (doc.Id == Guid.Empty) throw new NotFoundAppException();
        var isPosted = doc.Status == "POSTED";
        if (doc.Status is not ("DRAFT" or "POSTED"))
            throw new ValidationAppException("validation.shift_edit_locked");
        // مسودة سُدد منها آجلاً مقفولة عن تعديل الشفت كتعديل الشاشة.
        if (!isPosted && await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("""
                    SELECT EXISTS (SELECT 1 FROM operating_expense_payments
                                   WHERE expense_id = @id AND status = 'posted')
                    """, new { id = input.DocId }, tx, cancellationToken: ct)))
            throw new ValidationAppException("validation.deferred_draft_paid_locked");

        var newTreasuryId = doc.TreasuryId;
        if (input.Field == "treasury")
        {
            if (isPosted) throw new ValidationAppException("validation.shift_edit_locked");
            var treasury = GuidOrNull(input.NewValue)
                ?? throw new ValidationAppException("validation.required_fields");
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE operating_expenses SET treasury_id = @t WHERE id = @id",
                new { t = treasury, id = input.DocId }, tx, cancellationToken: ct));
            return true;
        }
        if (input.LineId is not { } lineId)
            throw new ValidationAppException("validation.required_fields");

        var line = await connection.QuerySingleOrDefaultAsync<(decimal Qty, decimal Price,
            decimal Amount, Guid AccountId)>(new CommandDefinition("""
            SELECT quantity AS Qty, unit_price AS Price, amount AS Amount, account_id AS AccountId
            FROM operating_expense_lines WHERE id = @id FOR UPDATE
            """, new { id = lineId }, tx, cancellationToken: ct));
        var delta = 0m;
        switch (input.Field)
        {
            case "description":
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE operating_expense_lines SET description = @v WHERE id = @id",
                    new { v = input.NewValue, id = lineId }, tx, cancellationToken: ct));
                break;
            case "account":
                var account = GuidOrNull(input.NewValue)
                    ?? throw new ValidationAppException("validation.required_fields");
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE operating_expense_lines SET account_id = @a WHERE id = @id",
                    new { a = account, id = lineId }, tx, cancellationToken: ct));
                break;
            case "quantity":
            {
                var qty = Dec(input.NewValue);
                if (qty <= 0) throw new ValidationAppException("validation.quantity_invalid");
                var amount = Math.Round(qty * line.Price, 2, MidpointRounding.AwayFromZero);
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE operating_expense_lines SET quantity = @qty, amount = @amount WHERE id = @id",
                    new { qty, amount, id = lineId }, tx, cancellationToken: ct));
                delta = amount - line.Amount;
                break;
            }
            case "unit_price":
            {
                var price = Dec(input.NewValue);
                if (price < 0) throw new ValidationAppException("validation.amount_invalid");
                var amount = Math.Round(line.Qty * price, 2, MidpointRounding.AwayFromZero);
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE operating_expense_lines SET unit_price = @price, amount = @amount WHERE id = @id",
                    new { price, amount, id = lineId }, tx, cancellationToken: ct));
                delta = amount - line.Amount;
                break;
            }
            case "amount":
            {
                var amount = Dec(input.NewValue);
                if (amount < 0) throw new ValidationAppException("validation.amount_invalid");
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE operating_expense_lines SET amount = @amount WHERE id = @id",
                    new { amount, id = lineId }, tx, cancellationToken: ct));
                delta = amount - line.Amount;
                break;
            }
            default:
                throw new ValidationAppException("validation.review_field_not_editable");
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE operating_expenses SET total_amount = COALESCE(
                (SELECT SUM(amount) FROM operating_expense_lines WHERE expense_id = @id), 0)
            WHERE id = @id
            """, new { id = input.DocId }, tx, cancellationToken: ct));

        // المستند المُرحَّل: قيد فرق بين حساب السطر وحساب الدفع/المورد بقيمة الفرق.
        if (isPosted && delta != 0)
        {
            Guid credit;
            Guid? supplierId = null;
            if (doc.TreasuryId is { } tid)
                credit = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                    "SELECT account_id FROM treasuries WHERE id = @id", new { id = tid }, tx,
                    cancellationToken: ct));
            else
            {
                credit = await NeedAccAsync(connection, tx, PostingKeys.SupplierPayable, ct);
                supplierId = doc.SupplierId;
            }
            var docNo = doc.DocNo ?? input.DocId.ToString("N")[..8];
            var amt = Math.Abs(delta);
            if (delta > 0)
                await PostDifferenceAsync(connection, tx, doc.BranchId, docNo,
                    line.AccountId, null, null, credit, null, supplierId, amt, input.DocId,
                    userId, ct);
            else
                await PostDifferenceAsync(connection, tx, doc.BranchId, docNo,
                    credit, null, supplierId, line.AccountId, null, null, amt, input.DocId,
                    userId, ct);
        }
        return true;
    }
}
