using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PartnerRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class PartnerRepository
{
    public async Task<PartnerOpeningBalanceEditResult> UpdateOpeningBalancesAsync(Guid customerId,
        Guid branchId, IReadOnlyList<PartnerOpeningBalanceEditLine> lines, Guid userId,
        CancellationToken ct = default)
    {
        if (branchId == Guid.Empty) throw new ValidationAppException("validation.branch_required");

        var submittedIds = lines.Where(l => l.BookingLineId.HasValue)
            .Select(l => l.BookingLineId!.Value).ToList();
        if (submittedIds.Count != submittedIds.Distinct().Count())
            throw new ValidationAppException("validation.duplicate_value");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // قفل حجوزات العميل الافتتاحية ومنع التعديل بعد التنفيذ/التحصيل/التسوية.
        var existing = (await connection.QueryAsync<OpeningBalanceRow>(new CommandDefinition(
            OpeningBalanceSelect +
            " ORDER BY b.booking_date, b.doc_no NULLS LAST, l.line_no FOR UPDATE OF b, l",
            new { customerId }, tx, cancellationToken: ct))).ToDictionary(r => r.BookingLineId);

        if (submittedIds.Any(id => !existing.ContainsKey(id)))
            throw new ValidationAppException("validation.booking_not_found");

        // البنود المسحوبة من الشاشة تُحذف — أما المقفلة (استُخدمت) فتبقى كما هي.
        var omittedRows = existing.Values
            .Where(r => !submittedIds.Contains(r.BookingLineId)).ToList();
        var keptLocked = omittedRows
            .Where(r => OpeningBalanceLockReason(r) is not null).ToList();
        var removedRows = omittedRows.Except(keptLocked).ToList();

        // الخدمات المطلوبة (الجديدة أو المعدَّلة) تُفحص مرة واحدة.
        var serviceIds = lines.Select(l => l.ServiceId
                ?? (l.BookingLineId is { } id && existing.TryGetValue(id, out var row)
                    ? row.ServiceId : (Guid?)null))
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
        var services = (await connection.QueryAsync<OpeningEditServiceRow>(new CommandDefinition("""
            SELECT id AS Id, base_unit_id AS BaseUnitId, item_type AS ItemType,
                   is_active AS IsActive, branch_id AS BranchId
            FROM items WHERE id = ANY(@serviceIds)
            """, new { serviceIds }, tx, cancellationToken: ct))).ToDictionary(s => s.Id);

        Guid? warehouseId = null;
        var changes = new List<PartnerOpeningBalanceChange>();
        var result = new PartnerOpeningBalanceEditResult
        {
            OldTotal = existing.Values.Sum(r => RoundAmount(r.Quantity * r.UnitPrice)),
            OldPaid = existing.Values.Sum(r => r.PaidAmount),
            NewTotal = keptLocked.Sum(r => RoundAmount(r.Quantity * r.UnitPrice)),
            NewPaid = keptLocked.Sum(r => r.PaidAmount)
        };
        var docDate = DateTime.UtcNow.Date;

        foreach (var line in lines)
        {
            OpeningBalanceRow? current = null;
            var bookingBranch = branchId;
            Guid serviceId;
            if (line.BookingLineId is { } bookingLineId)
            {
                current = existing[bookingLineId];
                bookingBranch = current.BranchId;
                serviceId = line.ServiceId ?? current.ServiceId;
            }
            else
            {
                serviceId = line.ServiceId
                    ?? throw new ValidationAppException("validation.required_fields");
            }

            var service = services.GetValueOrDefault(serviceId)
                ?? throw new ValidationAppException("validation.item_not_found");
            if (!service.IsActive) throw new ValidationAppException("validation.item_inactive");
            if (!string.Equals(service.ItemType, "SERVICE", StringComparison.OrdinalIgnoreCase))
                throw new ValidationAppException("validation.item_not_service");
            if (service.BranchId is { } itemBranch && itemBranch != bookingBranch)
                throw new ValidationAppException("validation.item_not_found");

            // السعر يُعتمد كما أدخله المستخدم (بأي دقة)، والإجمالي = الكمية × هذا السعر.
            // التحقق من المسدد يستخدم الإجمالي الأصلي والجديد معًا (انظر maxPaid أدناه) — 0220.
            var unitPrice = line.UnitPrice;

            var total = RoundAmount(line.Quantity * unitPrice);
            // المسدد يُحسب بدقة قرشين: كسور سعر الوحدة لا تمنع إدخال قيمة الإجمالي الظاهرة.
            var paid = RoundAmount(line.PaidAmount);
            var executedDue = RoundAmount(line.ExecutedDueAmount);
            if (executedDue < 0 || (executedDue > 0 && paid > 0))
                throw new ValidationAppException("validation.paid_exceeds_total");
            if (current is not null)
            {
                var quantityChanged = line.Quantity != current.Quantity;
                var priceChanged = unitPrice != current.UnitPrice;
                var totalChanged = total != RoundAmount(current.Quantity * current.UnitPrice);
                // تغيير الصنف وحده تغيير بنيوي: بدونه يمر الحفظ بلا أي كتابة إذا كانت
                // الكمية والسعر كما هما، فتظهر رسالة نجاح والصنف لا يتغير.
                var serviceChanged = serviceId != current.ServiceId;
                var structureChanged = serviceChanged || quantityChanged || priceChanged ||
                    totalChanged;
                var paidChanged = paid != current.PaidAmount ||
                    executedDue != current.ExecutedDueAmount;
                var structuralLock = OpeningBalanceLockReason(current);
                var canEditQuantityPrice = OpeningBalanceQuantityPriceEditable(current);
                var consumedQty = OpeningBalanceConsumedQty(current);

                // الخدمة مقفولة بعد أي استخدام، والكمية/السعر مقفولان إلا بعد تحويل جزئي
                // للجزء غير المحول فقط. المسدد يبقى قابلًا للتعديل بعد التنفيذ/التحصيل بحد
                // أقصى قيمة الخدمة ناقص الإيصالات، مع تسامح فروق الكسور ≤ 0.001.
                if ((structuralLock is not null && serviceId != current.ServiceId) ||
                    (structuralLock is not null && !canEditQuantityPrice &&
                        (quantityChanged || priceChanged)) ||
                    (paidChanged && !OpeningBalancePaidEditable(current)))
                    throw new ValidationAppException("validation.opening_balance_locked",
                        new Dictionary<string, string> { ["item"] = current.ServiceName });
                // لا تخفيض يمس المحول أو المنفذ أو المسوّى — رفض صريح بلا قص صامت.
                if (canEditQuantityPrice && line.Quantity < consumedQty)
                    throw new ValidationAppException(
                        "validation.opening_balance_quantity_below_used",
                        new Dictionary<string, string>
                        {
                            ["item"] = current.ServiceName,
                            ["min"] = consumedQty.ToString("0.##",
                                System.Globalization.CultureInfo.InvariantCulture)
                        });
                // حد المسدد: يُحسب من الإجمالي **بعد** تطبيق تعديل الكمية/السعر في نفس الحفظ
                // (الإجمالي القديم − إجمالي البند القديم + إجمالي البند الجديد − الإيصالات)،
                // فلا يُرفض رفع الإجمالي والمسدد معًا — 0220.
                var newBookingTotal = current.BookingTotal
                    - RoundAmount(current.Quantity * current.UnitPrice) + total;
                var maxPaid = Math.Max(OpeningBalanceMaxPaid(current),
                    newBookingTotal - current.ReceiptsAmount);
                if (paid < 0 || paid - maxPaid > PartnerOpeningBalanceRules.Tolerance)
                    throw new ValidationAppException("validation.paid_exceeds_total");

                if (structureChanged || paidChanged)
                {
                    if (structuralLock is null || canEditQuantityPrice)
                    {
                        // المحجوز = الكمية الجديدة ناقص المستهلك (محول/منفذ/مسوّى)،
                        // فحجز المستلم والرصيد المنقول إليه لا يتغيران إطلاقًا.
                        await connection.ExecuteAsync(new CommandDefinition("""
                            UPDATE booking_lines
                               SET item_id = @itemId, unit_id = @unitId, quantity = @quantity,
                                   unit_price = @unitPrice, net_amount = @total, total_amount = @total,
                                   reserved_qty = @reservedQty
                             WHERE id = @lineId
                            """, new
                        {
                            lineId = current.BookingLineId, itemId = serviceId,
                            unitId = service.BaseUnitId, quantity = line.Quantity,
                            unitPrice, total,
                            reservedQty = line.Quantity - consumedQty
                        }, tx, cancellationToken: ct));

                        await connection.ExecuteAsync(new CommandDefinition("""
                            UPDATE bookings
                               SET total_amount = @total, deposit_amount = @paid,
                                   opening_executed_due_amount = @executedDue,
                                   updated_by = @userId
                             WHERE id = @bookingId
                            """, new { total, paid, executedDue, userId,
                                bookingId = current.BookingId },
                            tx, cancellationToken: ct));
                    }
                    else
                    {
                        // تعديل المسدد/المنفذ غير المسدد فقط: لا لمس للكميات ولا للحركات.
                        await connection.ExecuteAsync(new CommandDefinition("""
                            UPDATE bookings
                               SET deposit_amount = @paid,
                                   opening_executed_due_amount = @executedDue,
                                   updated_by = @userId
                             WHERE id = @bookingId
                            """, new { paid, executedDue, userId,
                                bookingId = current.BookingId },
                            tx, cancellationToken: ct));
                    }

                    changes.Add(new PartnerOpeningBalanceChange
                    {
                        BookingId = current.BookingId, Action = "UPDATE",
                        OldValues = new
                        {
                            current.DocNo, current.ServiceId, current.Quantity, current.UnitPrice,
                            current.PaidAmount, Total = RoundAmount(current.Quantity * current.UnitPrice)
                        },
                        NewValues = new
                        {
                            current.DocNo, ServiceId = serviceId, line.Quantity,
                            unitPrice, PaidAmount = paid, Total = total
                        }
                    });
                    result.Updated++;
                }

                result.NewTotal += total;
                result.NewPaid += paid;
                continue;
            }
            else
            {
                warehouseId ??= await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                    SELECT w.id FROM warehouses w
                    JOIN warehouse_branches wb ON wb.warehouse_id = w.id
                    WHERE wb.branch_id = @branchId AND w.is_active
                    ORDER BY w.code LIMIT 1
                    """, new { branchId }, tx, cancellationToken: ct))
                    ?? throw new ValidationAppException("validation.warehouse_required");

                var bookingId = Guid.CreateVersion7();
                var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
                    SELECT next_document_number('BOOK'::varchar, @branchId::uuid, @docDate::date,
                                                'BK'::varchar, 6::smallint)
                    """, new { branchId, docDate }, tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO bookings (id, branch_id, doc_no, booking_date, status, customer_id,
                        source, total_amount, deposit_amount, opening_executed_due_amount,
                        notes, is_opening_balance, created_by)
                    VALUES (@bookingId, @branchId, @docNo, @docDate, 'confirmed', @customerId,
                            'opening', @total, @paid, @executedDue, @notes, true, @userId)
                    """, new { bookingId, branchId, docNo, docDate, customerId, total,
                        paid, executedDue, notes = OpeningBalanceNote, userId },
                    tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO booking_lines (booking_id, line_no, item_id, unit_id, warehouse_id,
                        quantity, unit_price, net_amount, tax_amount, total_amount, reserved_qty)
                    VALUES (@bookingId, 1, @itemId, @unitId, @warehouseId, @quantity, @unitPrice,
                            @total, 0, @total, @quantity)
                    """, new
                {
                    bookingId, itemId = serviceId, unitId = service.BaseUnitId,
                    warehouseId = warehouseId!.Value, quantity = line.Quantity,
                    unitPrice = line.UnitPrice, total
                }, tx, cancellationToken: ct));

                changes.Add(new PartnerOpeningBalanceChange
                {
                    BookingId = bookingId, Action = "INSERT",
                    NewValues = new
                    {
                        DocNo = docNo, ServiceId = serviceId, line.Quantity,
                        line.UnitPrice, PaidAmount = paid, Total = total
                    }
                });
                result.Added++;
            }

            result.NewTotal += total;
            result.NewPaid += paid;
        }

        foreach (var row in removedRows)
        {
            // تنفيذ ملغي وحده (بلا قيد أو مستند مخزون أو ملحق أو عمولة) لا يمنع
            // الحذف: يُحذف العكسي ثم الأصلي قبل الحجز، وأي تنفيذ آخر مقفل أعلاه
            // فلا يُمس تنفيذ قائم أو مرحّل.
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM booking_executions
                 WHERE booking_id = @id AND parent_execution_id IS NOT NULL
                   AND status = 'cancelled'
                   AND journal_entry_id IS NULL AND stock_document_id IS NULL;
                DELETE FROM booking_executions
                 WHERE booking_id = @id
                   AND status = 'cancelled'
                   AND journal_entry_id IS NULL AND stock_document_id IS NULL;
                DELETE FROM bookings WHERE id = @id
                """, new { id = row.BookingId }, tx, cancellationToken: ct));
            changes.Add(new PartnerOpeningBalanceChange
            {
                BookingId = row.BookingId, Action = "DELETE",
                OldValues = new
                {
                    row.DocNo, row.ServiceId, row.Quantity, row.UnitPrice,
                    row.PaidAmount, Total = RoundAmount(row.Quantity * row.UnitPrice)
                }
            });
            result.Removed++;
        }

        await tx.CommitAsync(ct);
        result.Changes = changes;
        return result;
    }
}
