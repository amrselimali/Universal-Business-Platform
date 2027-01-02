using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class TreasuryRepository
{
    /// <summary>
    /// تقرير الشفت (0077): جدول واحد للتحصيلات والإيرادات مرتب بالعميل، عدّ نقدية كل خزينة
    /// (بالمتوقع الحالي للشفت المفتوحة)، حركة عدادات الأجهزة، والملاحظات — ثم عملاء بلا
    /// متابعة وحجوزات/مواعيد الغد في نهاية التقرير.
    /// </summary>
    public async Task<ShiftReport> GetShiftReportAsync(Guid shiftId, CancellationToken ct = default)
    {
        var shift = await GetShiftAsync(shiftId, ct) ?? throw new NotFoundAppException();
        await using var connection = await _factory.OpenAsync(ct);
        // 0345: المغلق يعرض لقطته المثبتة (إغلاق/اعتماد/إصلاح) لا توليداً حياً،
        // والمفتوح — ومنه المعاد فتحه — حي كما كان. القديم بلا لقطة يثبت
        // بشكله الحالي عند أول فتح (EnsureLegacyShiftReportSnapshotAsync).
        if (shift.Status == ShiftStatuses.Closed &&
            await LoadShiftReportSnapshotAsync(connection, null, shiftId, ct) is { } snapshot)
        {
            // حالة الشفت والمراجعة الحالية فوق اللقطة (قفل Audit مثلاً)،
            // ومحتوى التقرير نفسه مثبت كما كان.
            snapshot.Shift.Status = shift.Status;
            snapshot.Shift.ReviewStatus = shift.ReviewStatus;
            snapshot.Shift.ReviewedAt = shift.ReviewedAt;
            snapshot.Shift.SettlementMode = shift.SettlementMode;
            snapshot.Shift.SettlementAmount = shift.SettlementAmount;
            snapshot.Shift.SettlementTreasuryAmount = shift.SettlementTreasuryAmount;
            snapshot.Shift.SettlementVoucherId = shift.SettlementVoucherId;
            // لقطة قديمة تحمل اسم الخزينة الافتراضية («نقدي») على سطر تسوية
            // بجزء خزيني صفر: تصحيح عرض فقط عند القراءة، اللقطة المحفوظة
            // والمبالغ لا تُمسّ.
            if (shift.SettlementTreasuryAmount == 0 && shift.SettlementAmount != 0)
                foreach (var line in snapshot.Lines.Where(l =>
                             l.Source is not null &&
                             l.Source.Contains("تسوية دكتور خارجى")))
                {
                    line.TreasuryName = "على حساب الدكتور";
                    line.TreasuryCode = null;
                    line.TreasuryType = null;
                }
            // لقطة ملتقطة قبل 0367 لشفت لم تُعتمد مراجعته: الجلسة
            // العلاجية فيها «غير مسددة» رغم تحميلها على الموظف، فيُصحح
            // عرضها وحده؛ المعتمد لا يُمسّ لا هو ولا لقطته.
            if (shift.ReviewStatus != ShiftReviewStatuses.Reviewed)
                await CorrectTreatmentSnapshotAsync(connection, shift, snapshot, ct);
            // كود العميلة الورقي تحت اسمها: لقطة ملتقطة قبل ظهوره لا تحمله،
            // فيُملأ عند القراءة برقم العميلة عرضًا فقط؛ أرقام اللقطة لا تُمسّ.
            await FillCustomerPaperCodesAsync(connection, null, snapshot.Lines, ct);
            await MaskSeniorNamesInSnapshotAsync(connection, null, snapshot, ct);
            await ApplyShiftAuditMarksAsync(snapshot, ct);
            return snapshot;
        }
        return await GenerateShiftReportAsync(shift, connection, null, CanViewSenior, true, ct);
    }

    /// <summary>
    /// الكود الورقي لكل عميلة في سطور التقرير من حقلها المخصص، بنفس تعريف
    /// رصيد العميل من الخدمات، يُجلب مرة واحدة بأرقام العميلات لا بأسمائهن.
    /// </summary>
    private static async Task FillCustomerPaperCodesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx,
        List<ShiftCollectionRow> lines, CancellationToken ct)
    {
        var ids = lines.Where(l => l.CustomerId is { } id && id != Guid.Empty)
            .Select(l => l.CustomerId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return;
        var codes = (await connection.QueryAsync<(Guid Id, string? PaperCode)>(
            new CommandDefinition("""
                SELECT c.id AS Id,
                       (SELECT NULLIF(BTRIM(c.custom_fields ->> d.field_key), '')
                        FROM custom_field_definitions d
                        WHERE d.entity_name = 'customers' AND d.is_active
                          AND (d.field_key ILIKE '%paper%'
                               OR d.field_key ILIKE '%waraq%'
                               OR d.label_ar LIKE '%ورق%'
                               OR d.label_en ILIKE '%paper%')
                        ORDER BY d.sort_order, d.field_key LIMIT 1) AS PaperCode
                FROM customers c
                WHERE c.id = ANY(@ids)
                """, new { ids }, tx, cancellationToken: ct)))
            .ToDictionary(x => x.Id, x => x.PaperCode);
        foreach (var line in lines)
            if (line.CustomerId is { } id && codes.TryGetValue(id, out var code))
                line.CustomerPaperCode = code;
    }

    /// <summary>
    /// توليد تقرير الشفت حياً من المستندات (0345): نفس حساب العرض الحالي
    /// حرفياً، بمعاملة اختيارية حتى تلتقط لقطة الإغلاق/الاعتماد داخل
    /// معاملتهما نفسها، وبعلم رؤية الإدارة العليا صريحاً حتى تحفظ اللقطة
    /// الأسماء الحقيقية ويُقنَّع عند العرض حسب صلاحية الناظر.
    /// </summary>
    private async Task<ShiftReport> GenerateShiftReportAsync(Shift shift,
        NpgsqlConnection connection, NpgsqlTransaction? tx, bool canViewSenior,
        bool applyAuditMarks, CancellationToken ct)
    {
        var shiftId = shift.Id;
        var args = new
        {
            shiftId, branchId = shift.BranchId, openedAt = shift.OpenedAt, until = shift.ClosedAt,
            // إغلاق آلي: لا يُدخل أحد قراءة فعلية، فتُؤخذ آخر قراءة مسجَّلة قبل فتح الشفت.
            autoClosed = shift.AutoClosed,
            // يوم الشفت: تُربط به ملاحظات التقرير (عملاء بلا متابعة/حجوزات الغد/مواعيد الغد)
            // بدلًا من تاريخ فتح التقرير، فلا تتغير ملاحظات الشفتات المقفولة — 0220.
            shiftDate = shift.OpenedAt.Date,
            reviewStatus = shift.ReviewStatus,
            // تقنيع أسماء موظفي الإدارة العليا عند العرض فقط (0326) — المبالغ كما هي.
            canViewSenior = canViewSenior
        };

        var report = new ShiftReport { Shift = shift, Notes = shift.Notes };

        report.Lines = (await connection.QueryAsync<ShiftCollectionRow>(new CommandDefinition("""
            WITH receipts AS (
                -- إيصال تسوية حساب العميل لا يُعرض هنا؛ يُجمَّع في سطر التسوية الواحد لكل عميل أدناه.
                -- تسوية شفت بجزء خزيني صفر مربوطة شكلياً بخزينة افتراضية في
                -- رأس السند؛ العرض «على حساب الدكتور» لا اسم تلك الخزينة.
                SELECT v.party_name AS CustomerName,
                       CASE WHEN v.is_shift_settlement
                                 AND COALESCE(v.settlement_treasury_amount, 0) = 0
                            THEN NULL::varchar ELSE t.treasury_type END AS TreasuryType,
                       CASE WHEN v.is_shift_settlement
                                 AND COALESCE(v.settlement_treasury_amount, 0) = 0
                            THEN NULL::varchar ELSE t.code END AS TreasuryCode,
                       CASE WHEN v.is_shift_settlement
                                 AND COALESCE(v.settlement_treasury_amount, 0) = 0
                            THEN 'على حساب الدكتور'::varchar ELSE t.name_ar END AS TreasuryName,
                       v.total_amount AS Collected,
                       0::numeric AS Revenue, 0::numeric AS Quantity, 0::numeric AS MeterUnits, NULL::text AS DeviceName,
                       NULL::text AS EmployeeName,
                       CASE WHEN v.receipt_type = 'UNALLOCATED_ADVANCE'
                            THEN 'دفعة مقدمة غير مخصصة'::text
                            ELSE (SELECT string_agg(i.name_ar || ' × ' ||
                                   trim(to_char(bl.quantity, 'FM999999990.##')), ' • ')
                        FROM booking_payments bp
                        JOIN booking_lines bl ON bl.booking_id = bp.booking_id
                        JOIN items i ON i.id = bl.item_id
                        WHERE bp.voucher_id = v.id) END AS ItemName,
                       0::numeric AS UnitPrice,
                       CASE WHEN v.is_shift_settlement THEN 'تسوية دكتور خارجى'::varchar
                            WHEN v.receipt_type = 'UNALLOCATED_ADVANCE'
                            THEN 'دفعة مقدمة غير مخصصة'::varchar
                            WHEN v.receipt_type = 'ADVANCE' THEN 'دفعة مقدمة'::varchar
                            ELSE 'تحصيل/قبض'::varchar END AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       CASE WHEN v.party_type = 'C' THEN v.party_id END AS CustomerId,
                       'receipt:' || v.id AS AuditKey,
                       (SELECT CASE WHEN COUNT(DISTINCT bp.booking_id) = 1
                                    THEN (array_agg(DISTINCT bp.booking_id))[1] END
                        FROM booking_payments bp WHERE bp.voucher_id = v.id) AS BookingId,
                       (SELECT CASE WHEN COUNT(DISTINCT bl.item_id) = 1
                                    THEN (array_agg(DISTINCT bl.item_id))[1] END
                        FROM booking_payments bp
                        JOIN booking_lines bl ON bl.booking_id = bp.booking_id
                        WHERE bp.voucher_id = v.id) AS ItemId,
                       NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM vouchers v
                JOIN treasuries t ON t.id = v.treasury_id
                WHERE v.branch_id = @branchId AND v.voucher_type = 'receipt'
                  AND v.status <> 'cancelled'
                  AND ((v.created_at >= @openedAt
                        AND (@until::timestamptz IS NULL
                             OR v.created_at <= @until::timestamptz))
                       -- عكس/معدّل تعديل إيصال أثناء مراجعة الشفت مربوط
                       -- به ولو أُنشئ بعد إغلاقه.
                       OR (v.shift_id = @shiftId
                           AND v.receipt_type IN ('REVERSAL', 'ADJUSTED'))
                       -- تحصيل حجز/تنفيذ فائت مربوط بهذا الشفت (0381) ولو أُنشئ بعد إغلاقه.
                       OR (v.shift_id = @shiftId AND EXISTS (
                               SELECT 1 FROM booking_payments bp
                               JOIN bookings mb ON mb.id = bp.booking_id
                               WHERE bp.voucher_id = v.id
                                 AND (mb.shift_id = @shiftId
                                 OR EXISTS (SELECT 1 FROM booking_executions be
                                            WHERE be.booking_id = mb.id
                                              AND be.shift_id = @shiftId)))))
                  AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                                  WHERE bs.voucher_id = v.id)
                  -- إيصال سداد ملحق الجلسة لا سطر مستقل: محصله على سطر الملحق — 0374.
                  AND NOT EXISTS (SELECT 1 FROM booking_session_supplements su
                                  JOIN booking_executions be2 ON be2.id = su.execution_id
                                  WHERE su.voucher_id = v.id AND su.status = 'active'
                                    AND (be2.shift_id = @shiftId
                                         OR (be2.shift_id IS NULL
                                             AND be2.created_at >= @openedAt
                                             AND (@until::timestamptz IS NULL
                                                  OR be2.created_at <= @until::timestamptz))))
            ), revenues AS (
                SELECT COALESCE(c.name_ar, d.party_name) AS CustomerName, NULL::varchar AS TreasuryType,
                       NULL::varchar AS TreasuryCode, NULL::varchar AS TreasuryName,
                       0::numeric AS Collected,
                       d.total AS Revenue, 0::numeric AS Quantity, 0::numeric AS MeterUnits, NULL::text AS DeviceName,
                       NULL::text AS EmployeeName, NULL::text AS ItemName, 0::numeric AS UnitPrice,
                       'فاتورة بيع'::varchar AS Source, NULL::text AS ComplaintEmployeeName,
                       NULL::uuid AS BookingLineId, d.customer_id AS CustomerId,
                       'sales_invoice:' || d.id AS AuditKey,
                       NULL::uuid AS BookingId, NULL::uuid AS ItemId, NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM commercial_documents d
                LEFT JOIN customers c ON c.id = d.customer_id
                WHERE d.branch_id = @branchId AND d.doc_type = 'sales_invoice'
                  AND d.status <> 'cancelled' AND d.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR d.created_at <= @until::timestamptz)
            ), executions AS (
                SELECT c.name_ar AS CustomerName,
                       CASE WHEN su.id IS NOT NULL AND sv.id IS NOT NULL THEN st.treasury_type
                            ELSE NULL::varchar END AS TreasuryType,
                       CASE WHEN su.id IS NOT NULL AND sv.id IS NOT NULL THEN st.code
                            ELSE NULL::varchar END AS TreasuryCode,
                       CASE WHEN su.id IS NOT NULL AND sv.id IS NOT NULL THEN st.name_ar
                            ELSE NULL::varchar END AS TreasuryName,
                       -- العلاجية محمَّلة على الموظف المسؤول: تحصيل منه لا من
                       -- العميلة، فيظهر في المحصل وإجماليه عرضاً فقط بلا خزينة
                       -- ولا أثر في متاحها أو متوقعها.
                       CASE WHEN su.id IS NOT NULL AND sv.id IS NOT NULL
                            THEN COALESCE(sv.total_amount, 0)
                            WHEN bl.operation_type = 'treatment'
                            THEN el.net_amount ELSE 0::numeric END AS Collected,
                       -- إيراد التنفيذ المحفوظ على السطر (سالب للعكس)، والهدية بلا إيراد.
                       CASE WHEN bl.operation_type = 'gift' THEN 0::numeric
                            ELSE el.net_amount END AS Revenue,
                       el.quantity AS Quantity, el.meter_units AS MeterUnits, fa.name_ar AS DeviceName,
                       CASE WHEN exe.is_senior_management AND NOT @canViewSenior
                            THEN 'موظف إدارة عليا' ELSE exe.name_ar END AS EmployeeName,
                       i.name_ar AS ItemName,
                       el.unit_price AS UnitPrice,
                       CASE WHEN su.id IS NOT NULL THEN 'ملحق جلسة'
                            WHEN bl.operation_type = 'treatment' THEN 'خدمة علاجية'
                            WHEN bl.operation_type = 'gift' THEN 'جلسة هدية'
                            ELSE 'تنفيذ خدمة محجوزة' END AS Source,
                       CASE WHEN bl.operation_type = 'treatment' THEN
                                CASE WHEN cause.is_senior_management AND NOT @canViewSenior
                                     THEN 'موظف إدارة عليا' ELSE cause.name_ar END
                       END AS ComplaintEmployeeName,
                       -- حالة السداد على التنفيذ الفعّال المعدّل فقط؛ الأصل المعكوس
                       -- والعكسي سطرا أثر تاريخي بلا وصف مسدد/غير مسدد — 0324.
                       CASE WHEN be.execution_type = 'REVERSAL'
                                 OR COALESCE(be.is_reversed, false)
                            THEN NULL::uuid ELSE bl.id END AS BookingLineId,
                       b.customer_id AS CustomerId,
                       'execution_line:' || el.id AS AuditKey,
                       b.id AS BookingId, el.item_id AS ItemId, el.employee_id AS EmployeeId,
                       CASE WHEN bl.operation_type = 'treatment' THEN bl.employee_id END AS ComplaintEmployeeId
                FROM booking_executions be
                JOIN booking_execution_lines el ON el.execution_id = be.id
                JOIN booking_lines bl ON bl.id = el.booking_line_id
                JOIN items i ON i.id = el.item_id
                JOIN bookings b ON b.id = be.booking_id
                JOIN customers c ON c.id = b.customer_id
                -- منفّذ الجلسة: الموظف المختار من نافذة تنفيذ الخدمة (el.employee_id) فقط.
                LEFT JOIN employees exe ON exe.id = el.employee_id
                LEFT JOIN fixed_assets fa ON fa.id = el.metered_asset_id
                -- متسبب الشكوى: الموظف المسجّل على بند الحجز عند تسجيل الخدمة العلاجية.
                LEFT JOIN employees cause ON cause.id = bl.employee_id
                LEFT JOIN booking_session_supplements su
                       ON su.execution_id = be.id AND su.status = 'active'
                -- محصل الملحق على سطره إن كان إيصال سداده في شفت التقرير نفسه؛
                -- إن سُدّد في شفت آخر يظهر إيصاله سطر تحصيل هناك بلا ازدواج.
                LEFT JOIN vouchers sv ON sv.id = su.voucher_id
                     AND sv.status <> 'cancelled'
                     AND (sv.shift_id = @shiftId
                          OR (sv.shift_id IS NULL AND sv.created_at >= @openedAt
                              AND (@until::timestamptz IS NULL
                                   OR sv.created_at <= @until::timestamptz)))
                LEFT JOIN treasuries st ON st.id = sv.treasury_id
                WHERE be.branch_id = @branchId AND be.status IN ('draft', 'posted')
                  -- الانتماء للشفت: مستند مربوط به (shift_id) يظهر دائمًا ولو أُنشئ بعد الإغلاق
                  -- — تعديل مسودة الشفت أثناء المراجعة يُنشئ مستندًا معدّلًا مسودة الآن فلا
                  -- يختفي سطر الخدمة من التقرير (0221) — أو مستند قديم بلا شفت داخل النافذة.
                  AND (be.shift_id = @shiftId
                       OR (be.shift_id IS NULL AND be.created_at >= @openedAt
                           AND (@until::timestamptz IS NULL
                                OR be.created_at <= @until::timestamptz)))
            ), transfers AS (
                -- المحوَّل منه: كمية سالبة ورصيد مدفوع منقول سالب بلا خزينة؛
                -- لا إيراد محاسبي عند التحويل نفسه (الإيراد عند التنفيذ فقط).
                SELECT fc.name_ar AS CustomerName, NULL::varchar AS TreasuryType,
                       NULL::varchar AS TreasuryCode, NULL::varchar AS TreasuryName,
                       (-COALESCE(alloc.paid_amount, 0)) AS Collected,
                       0::numeric AS Revenue,
                       (-stl.quantity) AS Quantity, 0::numeric AS MeterUnits, NULL::text AS DeviceName,
                       NULL::text AS EmployeeName, i.name_ar AS ItemName,
                       stl.unit_price AS UnitPrice, 'خدمات محولة'::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       st.from_customer_id AS CustomerId,
                       'transfer_line:' || stl.id || ':from' AS AuditKey,
                       NULL::uuid AS BookingId, stl.item_id AS ItemId, NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM service_transfers st
                JOIN service_transfer_lines stl ON stl.transfer_id = st.id
                JOIN items i ON i.id = stl.item_id
                JOIN customers fc ON fc.id = st.from_customer_id
                LEFT JOIN service_transfer_paid_allocations alloc
                       ON alloc.transfer_line_id = stl.id AND alloc.status = 'active'
                      -- إصلاح حالة قديمة لا يغيّر تقرير شفت مغلق/معتمد بأثر رجعي:
                      -- يظهر التحصيل المنقول في شفت التحويل الأصلي فقط إن كان
                      -- التخصيص موجوداً فيه أو صُحح قبل اعتماد مراجعته.
                      AND (NOT alloc.is_repair
                           OR alloc.repaired_at <= COALESCE(@until::timestamptz,
                                                            alloc.repaired_at)
                           OR (alloc.repaired_at >= @openedAt
                               AND @reviewStatus <> 'reviewed')
                           OR EXISTS (SELECT 1 FROM journal_entries ce
                                      WHERE ce.id = alloc.correction_journal_entry_id
                                        AND ce.shift_id = @shiftId))
                WHERE st.branch_id = @branchId AND st.status IN ('draft', 'posted')
                  AND st.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR st.created_at <= @until::timestamptz)
                UNION ALL
                -- المحوَّل إليه: كمية موجبة ورصيد مدفوع منقول موجب بلا خزينة؛
                -- صافي الكمية والتحصيل المنقول صفر، ولا إيراد مزدوج.
                SELECT tc.name_ar, NULL::varchar, NULL::varchar, NULL::varchar,
                       COALESCE(alloc.paid_amount, 0), 0::numeric,
                       stl.quantity, 0::numeric, NULL::text, NULL::text, i.name_ar, stl.unit_price,
                       'خدمات محولة'::varchar, NULL::text, NULL::uuid, st.to_customer_id,
                       'transfer_line:' || stl.id || ':to',
                       NULL::uuid, stl.item_id, NULL::uuid, NULL::uuid
                FROM service_transfers st
                JOIN service_transfer_lines stl ON stl.transfer_id = st.id
                JOIN items i ON i.id = stl.item_id
                JOIN customers tc ON tc.id = st.to_customer_id
                LEFT JOIN service_transfer_paid_allocations alloc
                       ON alloc.transfer_line_id = stl.id AND alloc.status = 'active'
                      -- إصلاح حالة قديمة لا يغيّر تقرير شفت مغلق/معتمد بأثر رجعي:
                      -- يظهر التحصيل المنقول في شفت التحويل الأصلي فقط إن كان
                      -- التخصيص موجوداً فيه أو صُحح قبل اعتماد مراجعته.
                      AND (NOT alloc.is_repair
                           OR alloc.repaired_at <= COALESCE(@until::timestamptz,
                                                            alloc.repaired_at)
                           OR (alloc.repaired_at >= @openedAt
                               AND @reviewStatus <> 'reviewed')
                           OR EXISTS (SELECT 1 FROM journal_entries ce
                                      WHERE ce.id = alloc.correction_journal_entry_id
                                        AND ce.shift_id = @shiftId))
                WHERE st.branch_id = @branchId AND st.status IN ('draft', 'posted')
                  AND st.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR st.created_at <= @until::timestamptz)
            ), transfer_corrections AS (
                -- إصلاح تحويل قديم شفته الأصلي مغلق/معتمد: يظهر في الشفت الحالي
                -- سطر قيد تصحيح واحد باسمي العميلتين والمبلغ، بلا كمية أو إيراد
                -- أو تحصيل نقدي أو خزينة، فلا يمس النقدية المتوقعة أو العدّ.
                SELECT 'من ' || fc.name_ar || ' إلى ' || tc.name_ar AS CustomerName,
                       NULL::varchar AS TreasuryType, NULL::varchar AS TreasuryCode,
                       NULL::varchar AS TreasuryName, 0::numeric AS Collected,
                       0::numeric AS Revenue, 0::numeric AS Quantity,
                       0::numeric AS MeterUnits, NULL::text AS DeviceName, NULL::text AS EmployeeName,
                       'قيد تصحيح نقل رصيد مدفوع ' || COALESCE(st.doc_no, '') || ' — ' ||
                       trim(to_char(COALESCE((
                           SELECT SUM(a.paid_amount)
                           FROM service_transfer_paid_allocations a
                           JOIN service_transfer_lines tl ON tl.id = a.transfer_line_id
                           WHERE tl.transfer_id = st.id), st.total_amount),
                           'FM999999990.00')) || ' (بلا حركة خزينة)' AS ItemName,
                       0::numeric AS UnitPrice,
                       'تصحيح تحويل خدمات قديم'::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       NULL::uuid AS CustomerId,
                       'transfer_correction:' || e.id AS AuditKey,
                       NULL::uuid AS BookingId, NULL::uuid AS ItemId, NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM journal_entries e
                JOIN service_transfers st ON st.id = e.source_id
                JOIN customers fc ON fc.id = st.from_customer_id
                JOIN customers tc ON tc.id = st.to_customer_id
                WHERE e.shift_id = @shiftId AND e.source_type IN ('service_transfer', 'service_transfer_correction',
                                   'service_transfer_reversal')
                  AND e.status IN ('draft', 'posted')
                  AND ((st.status = 'posted' AND e.id <> st.journal_entry_id)
                       OR (st.status = 'reversed'
                           AND e.id = st.reversal_journal_entry_id))
            ), settlement_cash AS (
                -- كل تسويات العميل في الشفت: صافي المبلغ (استرداد سالب/تحصيل موجب) مع خزينتها.
                SELECT s.customer_id,
                       ROUND(SUM(CASE WHEN cl.direction = 'collect' THEN cl.amount
                                      WHEN cl.direction = 'refund' THEN -cl.amount
                                      WHEN v.id IS NOT NULL THEN -v.total_amount
                                      ELSE 0 END), 2) AS collected,
                       MAX(t.treasury_type) AS treasury_type,
                       MAX(t.code) AS treasury_code, MAX(t.name_ar) AS treasury_name
                FROM customer_account_settlements s
                LEFT JOIN customer_account_settlement_cash_lines cl ON cl.settlement_id = s.id
                LEFT JOIN vouchers v ON v.id = s.voucher_id
                LEFT JOIN treasuries t ON t.id = s.treasury_id
                WHERE s.branch_id = @branchId AND s.created_at >= @openedAt
                  AND s.settlement_type <> 'branch_transfer'
                  AND (@until::timestamptz IS NULL OR s.created_at <= @until::timestamptz)
                GROUP BY s.customer_id
            ), settlement_totals AS (
                -- صافي الإيراد (فروق أسعار التسوية) ومجموع الكميات المسوّاة لكل عميل.
                SELECT s.customer_id,
                       COALESCE(SUM(l.settled_qty), 0) AS quantity,
                       ROUND(COALESCE(SUM(l.revenue_adjustment), 0), 2) AS revenue
                FROM customer_account_settlements s
                LEFT JOIN customer_account_settlement_lines l ON l.settlement_id = s.id
                WHERE s.branch_id = @branchId AND s.created_at >= @openedAt
                  AND s.settlement_type <> 'branch_transfer'
                  AND (@until::timestamptz IS NULL OR s.created_at <= @until::timestamptz)
                GROUP BY s.customer_id
            ), settlement_items AS (
                -- الخدمات المسوّاة مجمّعة لكل عميل مرة واحدة: «الصنف × مجموع الكمية».
                SELECT g.customer_id, string_agg(g.label, ' • ' ORDER BY g.label) AS item_name
                FROM (
                    SELECT s.customer_id,
                           i.name_ar || ' × ' ||
                           trim(to_char(SUM(l.settled_qty), 'FM999999990.##')) AS label
                    FROM customer_account_settlements s
                    JOIN customer_account_settlement_lines l ON l.settlement_id = s.id
                    JOIN items i ON i.id = l.item_id
                    WHERE s.branch_id = @branchId AND s.created_at >= @openedAt
                      AND s.settlement_type <> 'branch_transfer'
                      AND (@until::timestamptz IS NULL OR s.created_at <= @until::timestamptz)
                    GROUP BY s.customer_id, i.id, i.name_ar
                ) g
                GROUP BY g.customer_id
            ), settlements AS (
                -- تسوية حساب العميل في سطر واحد لكل عميل: تُجمع حركات كل عمود ويظهر الصافي.
                SELECT c.name_ar AS CustomerName, cash.treasury_type AS TreasuryType,
                       cash.treasury_code AS TreasuryCode, cash.treasury_name AS TreasuryName,
                       cash.collected AS Collected, COALESCE(tot.revenue, 0) AS Revenue,
                       COALESCE(tot.quantity, 0) AS Quantity, 0::numeric AS MeterUnits, NULL::text AS DeviceName,
                       NULL::text AS EmployeeName, items.item_name AS ItemName,
                       0::numeric AS UnitPrice, 'تسوية حساب عميل'::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       cash.customer_id AS CustomerId,
                       'settlement_customer:' || cash.customer_id AS AuditKey,
                       NULL::uuid AS BookingId, NULL::uuid AS ItemId, NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM settlement_cash cash
                JOIN customers c ON c.id = cash.customer_id
                LEFT JOIN settlement_totals tot ON tot.customer_id = cash.customer_id
                LEFT JOIN settlement_items items ON items.customer_id = cash.customer_id
            ), branch_transfers AS (
                -- تحويل لفرع آخر على الجاري — 0379: سطر سالب في شفت المصدر
                -- وموجب في شفت الهدف بقيمة المنقول (مستحق التسوية + الدفعة
                -- المقدمة المنقولة)، بلا خزينة وبلا أثر على متوقع النقدية.
                SELECT c.name_ar AS CustomerName, NULL::varchar AS TreasuryType,
                       NULL::varchar AS TreasuryCode,
                       ('جاري ' || tb.name_ar)::varchar AS TreasuryName,
                       (-(s.total_refund + s.transfer_advance_amount)) AS Collected,
                       COALESCE((SELECT SUM(l.revenue_adjustment)
                                 FROM customer_account_settlement_lines l
                                 WHERE l.settlement_id = s.id), 0) AS Revenue,
                       s.total_settled_qty AS Quantity, 0::numeric AS MeterUnits,
                       NULL::text AS DeviceName, NULL::text AS EmployeeName,
                       (SELECT string_agg(i.name_ar || ' × ' ||
                                trim(to_char(l.settled_qty, 'FM999999990.##')),
                                ' • ' ORDER BY l.line_no)
                        FROM customer_account_settlement_lines l
                        JOIN items i ON i.id = l.item_id
                        WHERE l.settlement_id = s.id) AS ItemName,
                       0::numeric AS UnitPrice, 'تحويل لفرع آخر'::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       s.customer_id AS CustomerId,
                       'branch_transfer:' || s.id || ':source' AS AuditKey,
                       NULL::uuid AS BookingId, NULL::uuid AS ItemId,
                       NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM customer_account_settlements s
                JOIN customers c ON c.id = s.customer_id
                JOIN branches tb ON tb.id = s.target_branch_id
                WHERE s.settlement_type = 'branch_transfer'
                  AND s.branch_id = @branchId AND s.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR s.created_at <= @until::timestamptz)
                UNION ALL
                SELECT c.name_ar, NULL::varchar, NULL::varchar,
                       ('جاري ' || sb.name_ar)::varchar,
                       (s.total_refund + s.transfer_advance_amount),
                       0::numeric, s.total_settled_qty, 0::numeric,
                       NULL::text, NULL::text,
                       (SELECT string_agg(i.name_ar || ' × ' ||
                                trim(to_char(l.settled_qty, 'FM999999990.##')),
                                ' • ' ORDER BY l.line_no)
                        FROM customer_account_settlement_lines l
                        JOIN items i ON i.id = l.item_id
                        WHERE l.settlement_id = s.id),
                       0::numeric, 'تحويل لفرع آخر'::varchar,
                       NULL::text, NULL::uuid, s.target_customer_id,
                       'branch_transfer:' || s.id || ':target',
                       NULL::uuid, NULL::uuid, NULL::uuid, NULL::uuid
                FROM customer_account_settlements s
                JOIN customers c ON c.id = s.target_customer_id
                JOIN branches sb ON sb.id = s.branch_id
                WHERE s.settlement_type = 'branch_transfer'
                  AND s.target_branch_id = @branchId AND s.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR s.created_at <= @until::timestamptz)
            ), doctor_refunds AS (
                -- تسوية دكتور خارجي سالبة: تُعرض كتحصيل سالب حتى يتساوى الإيراد والتحصيل.
                SELECT v.party_name AS CustomerName,
                       CASE WHEN COALESCE(v.settlement_treasury_amount, 0) = 0
                            THEN NULL::varchar ELSE t.treasury_type END AS TreasuryType,
                       CASE WHEN COALESCE(v.settlement_treasury_amount, 0) = 0
                            THEN NULL::varchar ELSE t.code END AS TreasuryCode,
                       CASE WHEN COALESCE(v.settlement_treasury_amount, 0) = 0
                            THEN 'على حساب الدكتور'::varchar ELSE t.name_ar END AS TreasuryName,
                       (-v.total_amount) AS Collected, 0::numeric AS Revenue,
                       0::numeric AS Quantity, 0::numeric AS MeterUnits, NULL::text AS DeviceName,
                       NULL::text AS EmployeeName, NULL::text AS ItemName,
                       0::numeric AS UnitPrice, 'تسوية دكتور خارجى'::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       CASE WHEN v.party_type = 'C' THEN v.party_id END AS CustomerId,
                       'doctor_refund:' || v.id AS AuditKey,
                       NULL::uuid AS BookingId, NULL::uuid AS ItemId, NULL::uuid AS EmployeeId, NULL::uuid AS ComplaintEmployeeId
                FROM vouchers v
                JOIN treasuries t ON t.id = v.treasury_id
                WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
                  AND v.is_shift_settlement AND v.status <> 'cancelled'
                  AND v.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR v.created_at <= @until::timestamptz)
            ), employee_sessions_rows AS (
                -- جلسة الموظف (0280): سطر إيراد + سطر تحصيل على حساب الموظف، كل سطر مستقل،
                -- والتحصيل هنا ليس نقدية ولا يمس أي خزينة — يُضاف لإجمالي تحصيلات الشفت فقط.
                -- عدد البلصات واسم الجهاز على سطر الإيراد وحده (مثل تنفيذ العميل) حتى
                -- يظهرا في العمود ويدخلا إجمالي البلصات مرة واحدة لا مرتين.
                SELECT COALESCE(c.name_ar, '—') AS CustomerName,
                       NULL::varchar AS TreasuryType, NULL::varchar AS TreasuryCode,
                       NULL::varchar AS TreasuryName,
                       0::numeric AS Collected, es.net_amount AS Revenue,
                       es.quantity AS Quantity, es.meter_units AS MeterUnits,
                       fa.name_ar AS DeviceName,
                       CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                            THEN 'موظف إدارة عليا' ELSE es.employee_name END AS EmployeeName,
                       es.item_name AS ItemName,
                       es.unit_price AS UnitPrice, 'جلسة موظف — إيراد'::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName, NULL::uuid AS BookingLineId,
                       es.customer_id AS CustomerId,
                       'employee_session:' || es.id || ':revenue' AS AuditKey,
                       NULL::uuid AS BookingId, es.item_id AS ItemId, es.employee_id AS EmployeeId,
                       NULL::uuid AS ComplaintEmployeeId
                FROM employee_sessions es
                LEFT JOIN customers c ON c.id = es.customer_id
                LEFT JOIN employees emp ON emp.id = es.employee_id
                LEFT JOIN fixed_assets fa ON fa.id = es.metered_asset_id
                WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
                  AND (es.shift_id = @shiftId
                       OR (es.shift_id IS NULL AND es.created_at >= @openedAt
                           AND (@until::timestamptz IS NULL
                                OR es.created_at <= @until::timestamptz)))
                UNION ALL
                SELECT COALESCE(c.name_ar, '—'), NULL::varchar, NULL::varchar, NULL::varchar,
                       es.total_amount, 0::numeric, es.quantity, 0::numeric, NULL::text,
                       CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                            THEN 'موظف إدارة عليا' ELSE es.employee_name END,
                       es.item_name, es.unit_price,
                       'جلسة موظف — تحصيل'::varchar, NULL::text, NULL::uuid, es.customer_id,
                       'employee_session:' || es.id || ':collection',
                       NULL::uuid, es.item_id, es.employee_id, NULL::uuid
                FROM employee_sessions es
                LEFT JOIN customers c ON c.id = es.customer_id
                LEFT JOIN employees emp ON emp.id = es.employee_id
                WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
                  AND (es.shift_id = @shiftId
                       OR (es.shift_id IS NULL AND es.created_at >= @openedAt
                           AND (@until::timestamptz IS NULL
                                OR es.created_at <= @until::timestamptz)))
            ), booking_charges_rows AS (
                -- تحميل جلسة محجوزة على موظف/حساب (0283): سطر تحصيل عادي داخل الجدول
                -- نفسه بسلوك سطر تحصيل جلسة الموظف — يدخل إجمالي المحصل، بلا إيراد
                -- (سُجل عند التنفيذ) وبلا خزينة فلا يمس حركة الخزائن ولا النقد المتوقع
                -- ولا العدّ. الانتماء بانتماء الشفت حصرًا، والمسودة والمُرحَّلة سواء.
                SELECT c.name_ar AS CustomerName,
                       NULL::varchar AS TreasuryType, NULL::varchar AS TreasuryCode,
                       NULL::varchar AS TreasuryName,
                       bc.amount AS Collected, 0::numeric AS Revenue,
                       COALESCE(bl.quantity, 0)::numeric AS Quantity,
                       0::numeric AS MeterUnits, NULL::text AS DeviceName,
                       CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                            THEN 'موظف إدارة عليا' ELSE bc.employee_name END AS EmployeeName,
                       COALESCE(i.name_ar,
                           (SELECT string_agg(i2.name_ar || ' × ' ||
                                       trim(to_char(bl2.quantity, 'FM999999990.##')), ' • ')
                            FROM booking_lines bl2
                            JOIN items i2 ON i2.id = bl2.item_id
                            WHERE bl2.booking_id = bc.booking_id)) AS ItemName,
                       COALESCE(bl.unit_price, 0)::numeric AS UnitPrice,
                       (CASE WHEN bc.charge_kind = 'employee'
                             THEN 'تحميل على موظف — ' || COALESCE(
                                  CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                                       THEN 'موظف إدارة عليا' ELSE bc.employee_name END, '—')
                                  || ' (' || CASE bc.employee_charge_type
                                                  WHEN 'treatment' THEN 'علاجي'
                                                  WHEN 'penalty' THEN 'جزائي'
                                                  ELSE 'جلسات موظفين' END || ')'
                             ELSE 'تحميل على حساب — ' || COALESCE(da.name_ar, '—')
                        END)::varchar AS Source,
                       NULL::text AS ComplaintEmployeeName,
                       bc.booking_line_id AS BookingLineId, bc.customer_id AS CustomerId,
                       'booking_charge:' || bc.id AS AuditKey,
                       bc.booking_id AS BookingId, bl.item_id AS ItemId, bc.employee_id AS EmployeeId,
                       NULL::uuid AS ComplaintEmployeeId
                FROM booking_charges bc
                JOIN customers c ON c.id = bc.customer_id
                LEFT JOIN booking_lines bl ON bl.id = bc.booking_line_id
                LEFT JOIN items i ON i.id = bl.item_id
                LEFT JOIN accounts da ON da.id = bc.debit_account_id
                LEFT JOIN employees emp ON emp.id = bc.employee_id
                WHERE bc.shift_id = @shiftId AND bc.status <> 'cancelled'
            )
            SELECT * FROM receipts
            UNION ALL SELECT * FROM revenues
            UNION ALL SELECT * FROM executions
            UNION ALL SELECT * FROM transfers
            UNION ALL SELECT * FROM transfer_corrections
            UNION ALL SELECT * FROM settlements
            UNION ALL SELECT * FROM branch_transfers
            UNION ALL SELECT * FROM doctor_refunds
            UNION ALL SELECT * FROM employee_sessions_rows
            UNION ALL SELECT * FROM booking_charges_rows
            ORDER BY CustomerName
            """, args, tx, cancellationToken: ct))).ToList();

        // ---- 0281: حالة سداد الخدمات المحجوزة + سطر لكل خدمة محجوزة ----
        // الشفت المفتوح: حساب حي (آخر موقف عند كل تحميل). المغلق: لقطة الإغلاق المبدئي.
        var serviceLines = shift.IsOpen
            ? await LoadShiftServiceLinesAsync(connection, tx, shiftId, shift.BranchId,
                shift.OpenedAt, null, ct)
            : await LoadFrozenServiceLinesAsync(connection, tx, shiftId, ct);
        // شفت مغلق قبل الترحيل 0281 (لا لقطة) ⇒ حساب حي حتى لحظة الإغلاق.
        if (!shift.IsOpen && serviceLines.Count == 0)
            serviceLines = await LoadShiftServiceLinesAsync(connection, tx, shiftId,
                shift.BranchId, shift.OpenedAt, shift.ClosedAt, ct);
        // سطور مجمدة قبل 0367 لشفت لم تُعتمد مراجعته: تصحيح حالة سداد
        // الحجز العلاجي وحده حتى لا تُبنى لقطة جديدة على «غير مسددة»
        // قديمة؛ المعتمد يبقى على لقطته المجمدة كما هي.
        if (!shift.IsOpen &&
            shift.ReviewStatus != ShiftReviewStatuses.Reviewed)
            await CorrectTreatmentServiceStatusAsync(connection, tx, shift,
                serviceLines, ct);

        var serviceByLine = serviceLines.ToDictionary(l => l.BookingLineId);
        foreach (var row in report.Lines)
        {
            if (row.BookingLineId is not { } lineId
                || !serviceByLine.TryGetValue(lineId, out var info)) continue;
            row.BookingId = info.BookingId;
            row.PurchaseDate = info.PurchaseDate;
            if (row.Source == "ملحق جلسة")
            {
                // مستحق الملحق وحده على سطره: غير المسدد منه بحد مستحق الحجز.
                row.DueAmount = Math.Min(info.DueAmount,
                    Math.Max(row.UnitPrice - row.Collected, 0));
                row.PaymentStatus = row.DueAmount > 0
                    ? ShiftPaymentStatuses.Unpaid : ShiftPaymentStatuses.Paid;
            }
            else
            {
                var supplementDue = report.Lines
                    .Where(r => r.Source == "ملحق جلسة" && r.BookingLineId == lineId)
                    .Sum(r => Math.Min(info.DueAmount,
                        Math.Max(r.UnitPrice - r.Collected, 0)));
                row.DueAmount = Math.Max(info.DueAmount - supplementDue, 0);
                row.PaymentStatus = info.IsPaid || row.DueAmount == 0
                    ? ShiftPaymentStatuses.Paid : ShiftPaymentStatuses.Unpaid;
            }
        }

        // الكود الورقي تحت اسم العميلة في صف ثانٍ، برقم العميلة لا باسمها.
        await FillCustomerPaperCodesAsync(connection, tx, report.Lines, ct);

        // تجميع العرض: نفس الحجز والخدمة والمنفّذ في سطر واحد (إيراد+تحصيل).
        report.Lines = ShiftReportGrouping.Group(report.Lines);

        // الخدمات غير المسددة → قسم الملاحظات أسفل التقرير (لا تُضاف لجدول التحصيل/الإيراد).
        // المعيار على مستوى الحجز، والقائمة للسطور المستهلكة فقط من الحجز غير المسدد.
        report.UnpaidServices = serviceLines.Where(l => !l.IsPaid && l.ConsumedQty > 0)
            .Select(l => new ShiftUnpaidServiceRow
            {
                BookingLineId = l.BookingLineId, BookingId = l.BookingId,
                CustomerName = l.CustomerName, ItemName = l.ItemName,
                EmployeeName = l.EmployeeIsSenior && !canViewSenior
                    ? "موظف إدارة عليا" : l.EmployeeName,
                EmployeeId = l.EmployeeId,
                PurchaseDate = l.PurchaseDate,
                RemainingQty = l.RemainingQty, UnitPrice = l.UnitPrice,
                DueAmount = l.DueAmount
            })
            .OrderBy(l => l.CustomerName, StringComparer.CurrentCulture)
            .ThenBy(l => l.PurchaseDate)
            .ToList();

        // عدّ الشفت يتقفل مرة واحدة: بعد اعتماد المراجعة لا يُنشئ التقرير عدّاً ولا
        // يصحّح أول مدة ولا يعيد حساب المتوقع/الفرق — يعرض المخزّن كما اعتُمد.
        var countLocked = shift.ReviewStatus == ShiftReviewStatuses.Reviewed;

        // ضمان ظهور كل خزائن الفرع النشطة (متابَعة أو لا) حتى للشفتات المفتوحة قبل الترحيل 0076.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO shift_cash_counts (id, shift_id, treasury_id, opening_cash, expected_cash, status)
            SELECT gen_random_uuid(), @shiftId, t.id,
                   COALESCE(prev.closing, 0),
                   COALESCE(prev.closing, 0),
                   CASE WHEN @isOpen THEN 'open' ELSE 'draft' END
            FROM treasuries t
            LEFT JOIN LATERAL (
                SELECT c2.counted_cash AS closing
                FROM shift_cash_counts c2
                JOIN cashier_shifts s2 ON s2.id = c2.shift_id
                WHERE c2.treasury_id = t.id AND s2.status = 'closed'
                  AND c2.counted_cash IS NOT NULL
                  AND s2.closed_at < @openedAt
                  AND s2.branch_id = @branchId
                ORDER BY s2.closed_at DESC NULLS LAST
                LIMIT 1
            ) prev ON true
            -- بلا عدّ سابق: أول المدة صفر، لا وراثة من حساب الأستاذ.
            WHERE (t.is_company_wide OR t.branch_id = @branchId
                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                              WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId)) AND t.is_active AND NOT t.payroll_only
              AND NOT @countLocked
            ON CONFLICT (shift_id, treasury_id) DO NOTHING
            """, new { shiftId, branchId = shift.BranchId, isOpen = shift.IsOpen, countLocked,
                openedAt = shift.OpenedAt },
            cancellationToken: ct));

        // تصحيح «أول المدة» لكل شفت: الرصيد المرحّل بالحسابات وقت الفتح
        // (= الرصيد الآن − الحركات المرحّلة منذ الفتح) + إيصالات (مسودات) الشفتات غير المرحّلة.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_cash_counts c
            SET opening_cash = x.opening
            FROM (
                SELECT t.id AS treasury_id,
                       COALESCE(prev.closing, 0) AS opening
                FROM treasuries t
                LEFT JOIN LATERAL (
                    SELECT c2.counted_cash AS closing
                    FROM shift_cash_counts c2
                    JOIN cashier_shifts s2 ON s2.id = c2.shift_id
                    WHERE c2.treasury_id = t.id AND s2.status = 'closed'
                      AND c2.counted_cash IS NOT NULL
                      AND s2.closed_at < @openedAt
                      AND s2.branch_id = @branchId
                    ORDER BY s2.closed_at DESC NULLS LAST
                    LIMIT 1
                ) prev ON true
                -- بلا عدّ سابق: أول المدة صفر، لا وراثة من حساب الأستاذ.
                WHERE (t.is_company_wide OR t.branch_id = @branchId
                   OR EXISTS (SELECT 1 FROM treasury_branches tb
                              WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId)) AND t.is_active AND NOT t.payroll_only
            ) x
            WHERE c.shift_id = @shiftId AND c.treasury_id = x.treasury_id AND NOT @countLocked
            """, new { shiftId, branchId = shift.BranchId, openedAt = shift.OpenedAt, countLocked },
            cancellationToken: ct));

        report.CashCounts = (await QueryCashCountsAsync(connection, shiftId, tx, ct,
            includePayrollOnly: countLocked)).ToList();
        decimal expectedTotal = 0;
        foreach (var count in report.CashCounts)
        {
            // الخزينة المربوطة بالفرع لكن غير المتابَعة في الشفت: أول مدتها صفر في
            // عدّ النقدية — الحركة كما هي والمتوقع = 0 + الحركة. القيمة المخزّنة
            // opening_cash في الصف لا تُمسّ (سجل تاريخي + تُستخدم في مطابقة الأستاذ
            // وحارس رصيد المصروفات)؛ التصفير هنا في العرض/الحساب فقط.
            if (!count.FollowInShift) count.OpeningCash = 0m;
            // «حركة اليوم» هي نفس صافي الحركة المستخدم في «النقد المتوقع» (بعد كل تعديلات
            // الشفت الإيصالات/المصروفات/السلف/التسليمات)، فيتحقق دائمًا:
            // النقد المتوقع = أول المدة + حركة اليوم — للشفت المفتوحة والمغلقة.
            if (countLocked)
            {
                // المعتمد كما هو: الحركة مشتقة من المتوقع المخزّن حتى تقفل المعادلة.
                count.Movement = Math.Round(count.ExpectedCash - count.OpeningCash, 2,
                    MidpointRounding.AwayFromZero);
            }
            else
            {
                var movement = await TreasuryMovementAsync(connection, tx, count.TreasuryId,
                    shift.BranchId, shiftId, shift.OpenedAt, shift.ClosedAt, ct,
                    countExpenseDocuments: true);
                count.Movement = Math.Round(movement, 2, MidpointRounding.AwayFromZero);
                count.ExpectedCash = Math.Round(count.OpeningCash + movement, 2,
                    MidpointRounding.AwayFromZero);
                count.Variance = count.CountedCash is { } counted
                    ? Math.Round(counted - count.ExpectedCash, 2, MidpointRounding.AwayFromZero)
                    : null;
            }
            expectedTotal += count.ExpectedCash;

            // تُحفظ القيم المحسوبة للشفت المفتوحة حتى يُبنى أي عدّ/فرق لاحق على المتوقع
            // الحالي؛ الشفت المغلقة سجل تاريخي يُعاد حساب عرضه فقط.
            if (!shift.IsOpen) continue;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE shift_cash_counts SET expected_cash = @expected, variance = @variance
                WHERE id = @id
                """, new { expected = count.ExpectedCash, variance = count.Variance,
                    id = count.Id }, tx, cancellationToken: ct));
        }
        shift.ExpectedCash = Math.Round(expectedTotal, 2, MidpointRounding.AwayFromZero);

        report.Meters = (await connection.QueryAsync<ShiftMeterMovementRow>(new CommandDefinition("""
            SELECT fa.id AS AssetId, fa.code AS Code, fa.name_ar AS NameAr,
                   fa.meter_unit_price AS MeterUnitPrice,
                   -- تسويات فرق الشفت لهذا الجهاز (موظفون) مجمَّعة — 0233.
                   COALESCE(adj.cnt, 0)::int AS AdjustmentCount,
                   COALESCE(adj.units, 0) AS AdjustmentUnits,
                   COALESCE(adj.total, 0) AS AdjustmentTotal,
                   adj.status AS AdjustmentEntryStatus,
                   -- أول المدة = آخر **قراءة فعلية** مسجَّلة قبل فتح الشفت (أياً كانت حالة الشفت
                   -- السابق) — نفس معاملة أرصدة أول المدة للخزائن، والافتراضي صفر.
                   COALESCE((SELECT r.value FROM asset_meter_readings r
                             WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                               AND r.created_at < @openedAt
                             ORDER BY r.created_at DESC, r.value DESC LIMIT 1), 0) AS Opening,
                   COALESCE(cons.consumed, 0) AS Consumed,
                   COALESCE(cons.employee_units, 0) AS EmployeeSessionUnits,
                   COALESCE((SELECT r.value FROM asset_meter_readings r
                             WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                               AND r.created_at < @openedAt
                             ORDER BY r.created_at DESC, r.value DESC LIMIT 1), 0)
                       + COALESCE(cons.consumed, 0) AS Closing,
                   -- القراءة الفعلية **غير محسوبة**: تُسجَّل فقط بالقيمة المُدخلة داخل الشفت
                   -- (قراءة يدوية) وبلا إدخال فارغة — فلا تتغيّر بعد «اعتماد المراجعة» عندما
                   -- يزيد ترحيل المسودات قيمة العداد الحالية للأصل. وفي **الإغلاق الآلي** بلا
                   -- إدخال: تُؤخذ آخر قراءة فعلية مسجَّلة قبل فتح الشفت أياً كانت حالة الشفت
                   -- السابق بدل الصفر.
                   COALESCE((SELECT r.value FROM asset_meter_readings r
                             WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                               AND r.created_at >= @openedAt
                               AND (@until::timestamptz IS NULL
                                    OR r.created_at <= @until::timestamptz)
                             ORDER BY r.created_at DESC, r.value DESC LIMIT 1),
                            CASE WHEN @autoClosed THEN
                                COALESCE((SELECT r.value FROM asset_meter_readings r
                                          WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                                            AND r.created_at < @openedAt
                                          ORDER BY r.created_at DESC, r.value DESC LIMIT 1), 0)
                            -- 0348: بلا قراءة يدوية داخل الشفت الخلية فارغة (null)
                            -- لا صفر، فتفرّق «لم تُدخل» عن «أُدخلت صفراً»؛
                            -- وتقارير الشفتات المقفلة المثبتة لقطة لا تتغير.
                            ELSE NULL END) AS Actual
            FROM fixed_assets fa
            -- تسويات فرق الشفت لهذا الجهاز مجمَّعة (قد تكون لعدة موظفين) — 0233.
            LEFT JOIN LATERAL (
                SELECT COUNT(*)::int AS cnt, SUM(ABS(a2.units)) AS units,
                       SUM(a2.total_amount) AS total,
                       CASE WHEN bool_or(COALESCE(e2.status, 'posted') = 'draft') THEN 'draft'
                            ELSE 'posted' END AS status
                FROM asset_meter_adjustments a2
                LEFT JOIN journal_entries e2 ON e2.id = a2.journal_entry_id
                WHERE a2.shift_id = @shiftId AND a2.asset_id = fa.id
            ) adj ON true
            LEFT JOIN LATERAL (
                SELECT SUM(units) AS consumed,
                       SUM(units) FILTER (WHERE source = 'employee') AS employee_units
                FROM (
                    SELECT el.meter_units AS units, 'execution' AS source
                    FROM booking_execution_lines el
                    JOIN booking_executions be ON be.id = el.execution_id
                    -- نفس انتماء سطور التنفيذ للشفت أعلاه: المستند المعدّل المسودة يبقى
                    -- محسوبًا في مستهلك العداد بعد الإغلاق (0221).
                    WHERE el.metered_asset_id = fa.id AND be.status IN ('draft', 'posted')
                      AND (be.shift_id = @shiftId
                           OR (be.shift_id IS NULL AND be.created_at >= @openedAt
                               AND (@until::timestamptz IS NULL
                                    OR be.created_at <= @until::timestamptz)))
                    UNION ALL
                    -- جلسات الموظفين (0330): وحداتها استهلاك مفسَّر في حركة العداد،
                    -- مسودة أو مرحّلة، بنفس انتماء الشفت.
                    SELECT es.meter_units AS units, 'employee' AS source
                    FROM employee_sessions es
                    WHERE es.metered_asset_id = fa.id AND es.status <> 'cancelled'
                      AND (es.shift_id = @shiftId
                           OR (es.shift_id IS NULL AND es.branch_id = @branchId
                               AND es.created_at >= @openedAt
                               AND (@until::timestamptz IS NULL
                                    OR es.created_at <= @until::timestamptz)))
                ) movement
            ) cons ON true
            WHERE fa.branch_id = @branchId AND fa.status <> 'DISPOSED'
              AND (fa.is_metered OR EXISTS (SELECT 1 FROM asset_meter_readings r
                                            WHERE r.asset_id = fa.id))
            ORDER BY fa.code
            """, args, tx, cancellationToken: ct))).ToList();

        report.Expenses = (await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   el.amount AS Amount, i.name_ar AS ItemName, el.quantity AS Quantity,
                   el.unit_price AS UnitPrice,
                   -- عمود الملاحظات: اسم الزر وحده في الأول — المخصص إن وجد
                   -- وإلا اسم زر المصروف الحالي المخصص في الإعدادات أو اسمه
                   -- الافتراضي — ثم البيان والملاحظات جنب بعض بلا تكرار،
                   -- وبعده اسم البند + الكمية + سعر الوحدة + اسم المورد.
                   concat_ws(' — ',
                       button_name.name,
                       CASE WHEN o.employee_advance_id IS NOT NULL
                            THEN CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                                      THEN 'موظف إدارة عليا' ELSE emp.name_ar END
                            END,
                       NULLIF(NULLIF(TRIM(el.description), ''), button_name.name),
                       CASE WHEN NULLIF(TRIM(o.notes), '') IS NULL
                                 OR TRIM(o.notes) = button_name.name
                                 OR TRIM(o.notes) = COALESCE(TRIM(el.description), '')
                            THEN NULL
                            ELSE TRIM(o.notes) END,
                       i.name_ar,
                       'الكمية: ' || trim(to_char(el.quantity, 'FM999999990.##')),
                       'سعر الوحدة: ' || trim(to_char(el.unit_price, 'FM999999990.00')),
                       s.name_ar) AS Description,
                   o.status AS Status, 'expense_line:' || el.id AS AuditKey
            FROM operating_expenses o
            JOIN operating_expense_lines el ON el.expense_id = o.id
            LEFT JOIN expense_button_definitions btn ON btn.id = o.custom_button_id
            LEFT JOIN LATERAL (
                SELECT CASE WHEN o.employee_advance_id IS NOT NULL
                            THEN COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'employee_deduction')), ''),
                                          'يخصم من موظف')
                            ELSE COALESCE(NULLIF(TRIM(btn.name), ''),
                                NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'expense')), ''),
                                'مصروف تشغيلي جديد') END AS name
            ) button_name ON true
            LEFT JOIN treasuries t ON t.id = o.treasury_id
            LEFT JOIN items i ON i.id = el.item_id
            LEFT JOIN suppliers s ON s.id = o.supplier_id
            LEFT JOIN employees emp ON emp.id = o.employee_id
            WHERE o.branch_id = @branchId
              AND (o.shift_id = @shiftId
                   OR (o.shift_id IS NULL AND o.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR o.created_at <= @until::timestamptz)))
            ORDER BY o.doc_date, o.doc_no, el.line_no
            """, args, tx, cancellationToken: ct))).ToList();

        // سدادات المصروفات الآجلة (0340): تظهر في مصروفات الشفت بسند صرفها،
        // وحركتها النقدية محسوبة أصلاً من سندات الصرف في TreasuryMovementAsync.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   p.amount AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   concat_ws(' — ', button_name.name, o.doc_no, s.name_ar,
                             NULLIF(NULLIF(TRIM(p.notes), ''),
                                    button_name.name)) AS Description,
                   'POSTED'::varchar AS Status,
                   'deferred_expense_payment:' || p.id AS AuditKey
            FROM operating_expense_payments p
            JOIN operating_expenses o ON o.id = p.expense_id
            JOIN suppliers s ON s.id = p.supplier_id
            JOIN treasuries t ON t.id = p.treasury_id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'deferred_payment')), ''),
                                'سداد مصروف آجل') AS name
            ) button_name ON true
            WHERE p.branch_id = @branchId AND p.status = 'posted'
              AND (p.shift_id = @shiftId
                   OR (p.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR p.created_at <= @until::timestamptz)
                       AND (p.shift_id IS NULL OR p.shift_id = @shiftId)))
              -- مصروف أُنشئ في الشفت نفسه ظاهر بسطوره أصلاً، فسداده لا
              -- يُضاف ثانية حتى لا تتضاعف قيمته في إجمالي مصروفات الشفت.
              AND NOT (COALESCE(o.shift_id = @shiftId, false)
                       OR (o.shift_id IS NULL AND o.created_at >= @openedAt
                           AND (@until::timestamptz IS NULL
                                OR o.created_at <= @until::timestamptz)))
            ORDER BY p.created_at
            """, args, tx, cancellationToken: ct)));

        // مرتجعات المشتريات: تُطرح من مصروفات الشفت (قيمة سالبة) وتظهر مسودة/مرحّلة.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   -prl.amount AS Amount, i.name_ar AS ItemName, prl.quantity AS Quantity,
                   prl.unit_price AS UnitPrice,
                   -- اسم الزر أولاً ثم رقم المستند والملاحظات والصنف والكمية
                   -- وسعر الوحدة (الأعمدة أُزيلت من الجدول).
                   concat_ws(' — ',
                       button_name.name,
                       NULLIF(TRIM(pr.doc_no), ''),
                       NULLIF(NULLIF(TRIM(pr.notes), ''), button_name.name),
                       i.name_ar,
                       'الكمية: ' || trim(to_char(prl.quantity, 'FM999999990.##')),
                       'سعر الوحدة: ' || trim(to_char(prl.unit_price, 'FM999999990.00')))
                       AS Description,
                   pr.status AS Status, 'purchase_return_line:' || prl.id AS AuditKey
            FROM purchase_returns pr
            JOIN purchase_return_lines prl ON prl.return_id = pr.id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'purchase_return')), ''),
                                'مرتجعات مشتريات') AS name
            ) button_name ON true
            LEFT JOIN treasuries t ON t.id = pr.treasury_id
            LEFT JOIN items i ON i.id = prl.item_id
            WHERE pr.branch_id = @branchId AND pr.created_at >= @openedAt
              AND (@until::timestamptz IS NULL OR pr.created_at <= @until::timestamptz)
            ORDER BY pr.doc_date, pr.doc_no, prl.line_no
            """, args, tx, cancellationToken: ct)));

        // تسليمات النقدية للحساب الوسيط تظهر كمصروف في الشفت (0080).
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   h.amount AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   -- عمود الملاحظات: اسم الزر + ملاحظات التسليم، أو الحساب
                   -- الوسيط عند غيابها أو تطابقها مع اسم الزر.
                   button_name.name || COALESCE(
                       ' — ' || NULLIF(NULLIF(TRIM(h.notes), ''), button_name.name),
                       ' إلى ' || a.name_ar) AS Description,
                   CASE WHEN je.status = 'posted' THEN 'POSTED' ELSE 'DRAFT' END::varchar
                       AS Status, 'cash_handover:' || h.id AS AuditKey
            FROM cash_handovers h
            JOIN treasuries t ON t.id = h.treasury_id
            JOIN accounts a ON a.id = h.clearing_account_id
            LEFT JOIN journal_entries je ON je.id = h.journal_entry_id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'cash_handover')), ''),
                                'تسليم نقدية') AS name
            ) button_name ON true
            WHERE h.branch_id = @branchId
              AND (h.shift_id = @shiftId
                   OR (h.shift_id IS NULL AND h.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR h.created_at <= @until::timestamptz)))
            ORDER BY h.created_at
            """, args, tx, cancellationToken: ct)));

        // عمولتا التحصيل لخزينة واحدة في سطر واحد: المحمَّلة على العميل (تُضاف) مع المحمَّلة
        // من مزود الخدمة (تُخصم) — صافي الأثر يُحسب ديناميكيًا من السندات، ولا يظهر سطر عند صفر.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   ROUND(SUM(v.provider_fee_total) - SUM(v.fee_total), 2) AS Amount,
                   NULL::text AS ItemName, 0::numeric AS Quantity, 0::numeric AS UnitPrice,
                   'عمولة التحصيل (عمولة العميل + عمولة مزود الخدمة)' AS Description,
                   'POSTED'::varchar AS Status, 'collection_fee:' || t.id AS AuditKey
            FROM vouchers v
            JOIN treasuries t ON t.id = v.treasury_id
            WHERE v.branch_id = @branchId AND v.voucher_type = 'receipt'
              AND v.status <> 'cancelled'
              AND NOT v.is_shift_settlement
              AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs WHERE bs.voucher_id = v.id)
              AND v.created_at >= @openedAt
              AND (@until::timestamptz IS NULL OR v.created_at <= @until::timestamptz)
            GROUP BY t.id, t.treasury_type, t.name_ar
            HAVING ROUND(SUM(v.provider_fee_total) - SUM(v.fee_total), 2) <> 0
            ORDER BY t.name_ar
            """, args, tx, cancellationToken: ct)));

        // عمولة تسليم النقدية (0082): مصروف إضافي في الشفت.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   h.commission_amount AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   button_name.name || ' — عمولة' AS Description,
                   CASE WHEN je.status = 'posted' THEN 'POSTED' ELSE 'DRAFT' END::varchar
                       AS Status,
                   'cash_handover_commission:' || h.id AS AuditKey
            FROM cash_handovers h
            JOIN treasuries t ON t.id = h.treasury_id
            LEFT JOIN journal_entries je ON je.id = h.journal_entry_id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'cash_handover')), ''),
                                'تسليم نقدية') AS name
            ) button_name ON true
            WHERE h.branch_id = @branchId AND h.commission_amount > 0
              AND (h.shift_id = @shiftId
                   OR (h.shift_id IS NULL AND h.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR h.created_at <= @until::timestamptz)))
            """, args, tx, cancellationToken: ct)));

        // سلف الموظفين المصروفة خلال الشفت تظهر كمصروف (0084).
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   a.amount AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   -- عمود الملاحظات: اسم الزر + اسم الموظف + ملاحظات السلفة.
                   button_name.name || ' — ' ||
                       CASE WHEN e.is_senior_management AND NOT @canViewSenior
                            THEN 'موظف إدارة عليا' ELSE e.name_ar END ||
                       COALESCE(' — ' || NULLIF(NULLIF(TRIM(a.notes), ''),
                                                button_name.name), '')
                       AS Description,
                   'POSTED'::varchar AS Status, 'employee_advance:' || a.id AS AuditKey
            FROM employee_advances a
            JOIN treasuries t ON t.id = a.treasury_id
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'employee_advance')), ''),
                                'صرف سلفة') AS name
            ) button_name ON true
            WHERE a.branch_id = @branchId AND a.created_at >= @openedAt
              AND a.status = 'posted'
              AND (@until::timestamptz IS NULL OR a.created_at <= @until::timestamptz)
            """, args, tx, cancellationToken: ct)));

        // دفعات المرتبات المصروفة من الخزائن داخل الشفت (0309): سطر «مرتبات مدفوعة» لكل
        // خزينة وطريقة سداد، بالمبلغ (مع عمولة التحويل المحمَّلة على الدفعة) — يظهر في
        // تقرير الشفت وشاشة الإغلاق قبل العدّ، ويطابق خصم TreasuryMovementAsync.
        // ربط الدفعة بالشفت هو نفسه: القيد مربوط بالشفت (بوابة الشفت) أو الدفعة بلا شفت
        // داخل نافذة الشفت. لا يُضاف أي سطر مرتين: كل دفعة تخرج من خزينتها مرة واحدة.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   SUM(p.amount + p.transfer_fee) AS Amount,
                   NULL::text AS ItemName, 0::numeric AS Quantity, 0::numeric AS UnitPrice,
                   'مرتبات مدفوعة — ' || COALESCE(m.name_ar, p.payment_method_code) AS Description,
                   CASE WHEN bool_and(pe.status = 'posted') THEN 'POSTED'::varchar
                        ELSE 'DRAFT'::varchar END AS Status,
                   'payroll:' || t.id || ':' ||
                   COALESCE(m.name_ar, p.payment_method_code) AS AuditKey
            FROM payroll_payments p
            JOIN journal_entries pe ON pe.id = p.journal_entry_id
            JOIN treasuries t ON t.id = p.treasury_id
            LEFT JOIN treasury_methods m ON m.code = p.payment_method_code
                                        AND m.treasury_id = p.treasury_id
            WHERE pe.branch_id = @branchId AND p.status = 'paid' AND NOT t.payroll_only
              AND (pe.shift_id = @shiftId
                   OR (pe.shift_id IS NULL AND p.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR p.created_at <= @until::timestamptz)))
            GROUP BY t.id, t.treasury_type, t.code, t.name_ar,
                     COALESCE(m.name_ar, p.payment_method_code)
            ORDER BY t.code, 4
            """, args, tx, cancellationToken: ct)));

        // عملاء بلا متابعة أو حجز مستقبلي: يُعرض العدد فقط (بلا بيان تفصيلي) — 0094.
        // عملاء بلا متابعة أو حجز مستقبلي — مربوطة بيوم الشفت نفسه لا بتاريخ فتح التقرير.
        report.IdleCustomersCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int
            FROM customers c
            WHERE c.is_active AND c.branch_id = @branchId
              AND NOT EXISTS (
                  SELECT 1 FROM bookings b
                  WHERE b.customer_id = c.id AND b.status NOT IN ('cancelled', 'reversed')
                    AND COALESCE(b.starts_at::date, b.booking_date) > @shiftDate::date)
              AND NOT EXISTS (
                  SELECT 1 FROM follow_ups f
                  WHERE f.customer_id = c.id AND f.status = 'pending'
                    AND f.due_at::date > @shiftDate::date)
            """, args, tx, cancellationToken: ct));

        // حجوزات اليوم التالي للشفت = **حجوزات المواعيد** فقط (التي لها موعد starts_at)،
        // وليس حجوزات الخدمة التي بلا موعد — والتاريخ بتاريخ الموعد لا تاريخ المستند — 0094.
        report.TomorrowBookingsCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int
            FROM bookings b
            WHERE b.branch_id = @branchId
              AND b.starts_at IS NOT NULL
              AND b.starts_at::date = @shiftDate::date + 1
              AND b.status = 'confirmed'
            """, args, tx, cancellationToken: ct));

        // حجوزات المواعيد غير المؤكدة في اليوم التالي (باستثناء الملغى والمنتهي) — 0095.
        report.TomorrowBookingsUnconfirmedCount = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition("""
            SELECT count(*)::int
            FROM bookings b
            WHERE b.branch_id = @branchId
              AND b.starts_at IS NOT NULL
              AND b.starts_at::date = @shiftDate::date + 1
              AND b.status NOT IN ('confirmed', 'cancelled', 'expired')
            """, args, tx, cancellationToken: ct));

        report.TomorrowAppointments = (await connection.QueryAsync<ShiftAppointmentRow>(new CommandDefinition("""
            SELECT a.id AS Id,
                   CASE WHEN e.is_senior_management AND NOT @canViewSenior
                        THEN 'موظف إدارة عليا' ELSE e.name_ar END AS EmployeeName,
                   a.employee_id AS EmployeeId,
                   c.name_ar AS CustomerName,
                   a.starts_at AS StartsAt, a.ends_at AS EndsAt, a.status AS Status
            FROM appointments a
            JOIN employees e ON e.id = a.employee_id
            LEFT JOIN customers c ON c.id = a.customer_id
            WHERE a.branch_id = @branchId AND a.starts_at::date = @shiftDate::date + 1
              AND a.status <> 'cancelled'
            ORDER BY a.starts_at
            """, args, tx, cancellationToken: ct))).ToList();

        // تحويلات بين الخزائن (0363): سطران بنفس رقم السند، خارج من
        // المرسلة بموجب وداخل للمستلمة بسالب في مصروفات الشفت، صافي
        // صفر داخل الفرع، وحركة كل خزينة ومتوقعها محسوبان أصلًا من
        // سند التحويل فلا يتغير حساب. المسودة والمرحّل غير الملغى.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   v.total_amount AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   concat_ws(' — ', button_name.name,
                       'إلى ' || tt.name_ar,
                       COALESCE(v.doc_no, 'مسودة'),
                       NULLIF(NULLIF(TRIM(v.notes), ''), button_name.name)) AS Description,
                   CASE WHEN v.status = 'posted' THEN 'POSTED'::varchar
                        ELSE 'DRAFT'::varchar END AS Status,
                   'treasury_transfer_out:' || v.id AS AuditKey
            FROM vouchers v
            JOIN treasuries t ON t.id = v.treasury_id
            JOIN treasuries tt ON tt.id = v.to_treasury_id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'treasury_transfer')), ''),
                                'تحويل بين الخزائن') AS name
            ) button_name ON true
            WHERE v.voucher_type = 'transfer' AND v.status <> 'cancelled'
              AND v.branch_id = @branchId
              AND (v.shift_id = @shiftId
                   OR (v.shift_id IS NULL AND v.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR v.created_at <= @until::timestamptz)))
            ORDER BY v.created_at
            """, args, tx, cancellationToken: ct)));
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT tt.treasury_type AS TreasuryType, tt.code AS TreasuryCode, tt.name_ar AS TreasuryName,
                   -v.total_amount AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   concat_ws(' — ', button_name.name,
                       'من ' || t.name_ar,
                       COALESCE(v.doc_no, 'مسودة'),
                       NULLIF(NULLIF(TRIM(v.notes), ''), button_name.name)) AS Description,
                   CASE WHEN v.status = 'posted' THEN 'POSTED'::varchar
                        ELSE 'DRAFT'::varchar END AS Status,
                   'treasury_transfer_in:' || v.id AS AuditKey
            FROM vouchers v
            JOIN treasuries t ON t.id = v.treasury_id
            JOIN treasuries tt ON tt.id = v.to_treasury_id
            LEFT JOIN LATERAL (
                SELECT COALESCE(NULLIF(TRIM((SELECT custom_name
                                             FROM builtin_expense_button_definitions
                                             WHERE button_key = 'treasury_transfer')), ''),
                                'تحويل بين الخزائن') AS name
            ) button_name ON true
            WHERE v.voucher_type = 'transfer' AND v.status <> 'cancelled'
              AND v.branch_id = @branchId
              AND (v.shift_id = @shiftId
                   OR (v.shift_id IS NULL AND v.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR v.created_at <= @until::timestamptz)))
            ORDER BY v.created_at
            """, args, tx, cancellationToken: ct)));

        // تسوية حساب وسيط (بطاقة/محفظة/شيك): تظهر في جدول المصروفات بإشارة نقد الخزينة —
        // موجب = دخول نقد للخزينة (يُخصم من المصروفات)، سالب = خروج نقد (يضاف للمصروفات) — 0219.
        report.Expenses.AddRange(await connection.QueryAsync<ShiftExpenseRow>(new CommandDefinition("""
            SELECT t.treasury_type AS TreasuryType, t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   (-cs.amount) AS Amount, NULL::text AS ItemName, 0::numeric AS Quantity,
                   0::numeric AS UnitPrice,
                   ('تسوية حساب وسيط — ' || a.name_ar ||
                    COALESCE(' (' || cs.reference || ')', '')) AS Description,
                   CASE WHEN e.status = 'posted' THEN 'POSTED' ELSE 'DRAFT' END AS Status,
                   'clearing_settlement:' || cs.id AS AuditKey
            FROM treasury_clearing_settlements cs
            JOIN treasuries t ON t.id = cs.treasury_id
            JOIN accounts a ON a.id = cs.clearing_account_id
            LEFT JOIN journal_entries e ON e.id = cs.journal_entry_id
            WHERE cs.branch_id = @branchId
              AND (cs.shift_id = @shiftId
                   OR (cs.shift_id IS NULL AND cs.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR cs.created_at <= @until::timestamptz)))
            ORDER BY cs.created_at
            """, args, tx, cancellationToken: ct)));

        // علامات Audit المحفوظة (0317) على صفوف الأجزاء الثلاثة بهوياتها الثابتة؛
        // الخدمة تُخفيها عمّن لا يملك صلاحية Audit قبل وصول التقرير للواجهة.
        if (applyAuditMarks) await ApplyShiftAuditMarksAsync(report, ct);
        return report;
    }

    /// <summary>حركة عدادات الأجهزة في الشفت (للجزء المستقل في شاشة الشفتات).</summary>
    public async Task<IReadOnlyList<ShiftMeterMovementRow>> ListShiftMetersAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        var report = await GetShiftReportAsync(shiftId, ct);
        return report.Meters;
    }
}

