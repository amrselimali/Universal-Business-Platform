using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class TreasuryRepository
{
    /// <summary>
    /// إغلاق شفت الفرع (0076): المتوقع لكل خزينة = لقطة افتتاحها + حركتها خلال الشفت،
    /// والنقد الفعلي يُدخل يدوياً لكل خزينة ويُحفظ **مسودة** (draft) مع الفرق — بلا أي
    /// ترحيل للحسابات؛ الترحيل يتم باعتماد المحاسب. counts = null يعني إغلاقاً آلياً
    /// يُحافَظ فيه على العدّ المُدخَل أثناء الشفت، والمتوقع فقط لمن لم تُعَدّ.
    /// </summary>
    public async Task<Shift> CloseShiftAsync(Guid shiftId,
        IReadOnlyList<ShiftCashCountInput>? counts, ShiftSettlementInput? settlement,
        Guid userId, bool autoClosed, CancellationToken ct = default)
    {
        if (counts is not null && counts.Any(c => c.CountedCash < 0))
            throw new ValidationAppException("validation.shift_counted_cash");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var shift = await connection.QuerySingleOrDefaultAsync<ShiftRow>(new CommandDefinition(
            ShiftSelect + " WHERE s.id = @shiftId FOR UPDATE OF s", new { shiftId }, tx,
            cancellationToken: ct)) ?? throw new NotFoundAppException();
        if (shift.Status != ShiftStatuses.Open)
            throw new ValidationAppException("validation.shift_not_open");

        // 0348: شرط إدخال النقد المعدود وقراءة الأجهزة قبل إقفال الشفت
        // المفتوح يدوياً — إعداد لكل فرع افتراضيه مقفول، والفحص هنا على
        // الخادم داخل معاملة الإقفال قبل أي كتابة، والإقفال الآلي بره
        // الشرط تماماً فيقفل كما كان.
        if (!autoClosed)
            await EnsureShiftCloseEntriesAsync(connection, tx, shift, counts, ct);

        // إنشاء تسوية الدكتور قبل حساب النقد المتوقع حتى يدخل الجزء المسدد من الخزينة في الحركة.
        await CreateExternalDoctorSettlementAsync(connection, tx, shift, settlement, userId,
            autoClosed, ct);
        // 0321: ربط الدفعة المقدمة وسند التسوية بالحجوزات المنفذة قبل لقطتي
        // حالة السداد ورصيد العملاء، فلا يظهر المسدد «غير مسدد».
        await AllocateExternalDoctorSettlementAsync(connection, tx, shift, userId, ct);

        var rows = (await QueryCashCountsAsync(connection, shiftId, tx, ct)).ToList();
        decimal totalExpected = 0, totalCounted = 0, totalVariance = 0;

        foreach (var row in rows)
        {
            var movement = await TreasuryMovementAsync(connection, tx, row.TreasuryId,
                shift.BranchId, shiftId, shift.OpenedAt, null, ct, countExpenseDocuments: true);
            // النقد المتوقع = أول المدة + حركة اليوم (محصَّل شامل عمولة العميل − عمولة المزود) (0079).
            // الخزينة المربوطة بالفرع لكن غير المتابَعة في الشفت: أول مدتها صفر — نفس
            // قاعدة تقرير الشفت — فيساوي المتوقع حركة اليوم؛ الحركة نفسها بلا تعديل.
            var opening = row.FollowInShift ? row.OpeningCash : 0m;
            var expected = Math.Round(opening + movement, 2,
                MidpointRounding.AwayFromZero);
            // الإغلاق الآلي (counts = null) يحافظ على العدّ المُدخَل والشفت مفتوح
            // (row.CountedCash)؛ المتوقع فقط للخزينة اللي محدش عدّها — حتى لا يمسح
            // الإغلاق الآلي فروقاً سُجّلت فعلاً ويصفّرها.
            var counted = counts?.FirstOrDefault(c => c.TreasuryId == row.TreasuryId)?.CountedCash
                          ?? row.CountedCash
                          ?? expected;
            counted = Math.Round(counted, 2, MidpointRounding.AwayFromZero);
            var variance = Math.Round(counted - expected, 2, MidpointRounding.AwayFromZero);

            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE shift_cash_counts
                SET expected_cash = @expected, counted_cash = @counted, variance = @variance,
                    status = 'draft'
                WHERE id = @id
                """, new { expected, counted, variance, id = row.Id }, tx, cancellationToken: ct));

            totalExpected += expected; totalCounted += counted; totalVariance += variance;
        }

        // خزائن أُضيفت بعد فتح الشفت: تُسجَّل مسودة كذلك حتى تُراجَع —
        // وخزينة «للمرتبات فقط» لا صف عدّ لها ولا تدخل إجماليات الشفت.
        var payrollOnlyIds = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM treasuries WHERE payroll_only", transaction: tx,
            cancellationToken: ct))).ToHashSet();
        foreach (var input in (counts ?? Array.Empty<ShiftCashCountInput>())
                 .Where(c => rows.All(r => r.TreasuryId != c.TreasuryId)
                             && !payrollOnlyIds.Contains(c.TreasuryId)))
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO shift_cash_counts (id, shift_id, treasury_id, opening_cash,
                    expected_cash, counted_cash, variance, status)
                VALUES (@id, @shiftId, @treasuryId, 0, 0, @counted, @counted, 'draft')
                ON CONFLICT (shift_id, treasury_id) DO NOTHING
                """, new
            {
                id = Guid.CreateVersion7(), shiftId, treasuryId = input.TreasuryId,
                counted = Math.Round(input.CountedCash, 2, MidpointRounding.AwayFromZero)
            }, tx, cancellationToken: ct));
            totalCounted += input.CountedCash;
            totalVariance += input.CountedCash;
        }

        await CaptureReviewItemsAsync(connection, tx, shift, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE cashier_shifts SET expected_cash = @expected, counted_cash = @counted,
                variance = @variance, status = 'closed', closed_at = now(), closed_by = @userId,
                auto_closed = @autoClosed, review_status = 'pending', updated_by = @userId
            WHERE id = @shiftId
            """, new
        {
            expected = Math.Round(totalExpected, 2), counted = Math.Round(totalCounted, 2),
            variance = Math.Round(totalVariance, 2), userId, autoClosed, shiftId
        }, tx, cancellationToken: ct));

        // 0362: إقفال فترة الفتح الجارية بنفس لحظة إقفال الشفت (now()
        // واحدة داخل المعاملة)؛ شفت بلا فترة (مزروع مباشرة) لا يتأثر.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_open_periods SET closed_at = now()
            WHERE shift_id = @shiftId AND closed_at IS NULL
            """, new { shiftId }, tx, cancellationToken: ct));

        // 0281: لقطة حالة سداد الخدمات المحجوزة عند الإغلاق المبدئي (لا تتغير بعدها).
        await SnapshotServiceStatusAsync(connection, tx, shiftId, userId, ct);

        // 0318: لقطة رصيد عملاء التقرير لحظة الإغلاق، داخل معاملة الإغلاق
        // نفسها — إما يغلق الشفت ولقطته معاً أو يتراجعان معاً.
        var closedAtUtc = await connection.ExecuteScalarAsync<DateTime>(
            new CommandDefinition(
                "SELECT closed_at FROM cashier_shifts WHERE id = @shiftId",
                new { shiftId }, tx, cancellationToken: ct));
        var closedAt = new DateTimeOffset(
            DateTime.SpecifyKind(closedAtUtc, DateTimeKind.Utc));
        await CaptureShiftBalanceSnapshotAsync(connection, tx, shiftId,
            shift.BranchId, shift.OpenedAt, closedAt, closedAt, userId,
            "close", ct);

        // 0345: لقطة كاملة للتقرير داخل معاملة الإغلاق نفسها — إما يغلق
        // الشفت ولقطته معاً أو يتراجعان معاً.
        var closedRow = await connection.QuerySingleAsync<ShiftRow>(new CommandDefinition(
            ShiftSelect + " WHERE s.id = @shiftId", new { shiftId }, tx,
            cancellationToken: ct));
        await CaptureShiftReportSnapshotAsync(connection, tx, closedRow,
            "close", null, userId, ct);

        await tx.CommitAsync(ct);
        return (await GetShiftAsync(shiftId, ct))!;
    }

    /// <summary>
    /// 0348: عند تفعيل إعداد الفرع لا يُقفل الشفت المفتوح يدوياً قبل إدخال
    /// النقد المعدود لكل خزينة متابَعة في الشفت (الخلية الفارغة null غير
    /// الصفر المدخل) وقراءة يدوية داخل الشفت لكل جهاز بعدّاد نشط في الفرع
    /// (الظاهر لمجرد قراءة قديمة وعدّاده ملغي لا يُطلب). رسالة الرفض تسمّي
    /// الخزينة/الجهاز الناقص بالاسم. نفس قائمة الناقص لعرضها مع أسباب رفض الإقفال الأخرى في رسالة واحدة
    /// (دوام اليوم التالي) بدل التوقف عند أول سبب — الفحص الحاسم يبقى داخل
    /// معاملة الإقفال في EnsureShiftCloseEntriesAsync.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListMissingShiftCloseEntriesAsync(Guid shiftId,
        IReadOnlyList<ShiftCashCountInput>? counts, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var shift = await connection.QuerySingleOrDefaultAsync<ShiftRow>(new CommandDefinition(
            ShiftSelect + " WHERE s.id = @shiftId", new { shiftId },
            cancellationToken: ct));
        if (shift is null || shift.Status != ShiftStatuses.Open) return [];
        return await MissingShiftCloseEntriesAsync(connection, null, shift, counts, ct);
    }

    private static async Task EnsureShiftCloseEntriesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftRow shift,
        IReadOnlyList<ShiftCashCountInput>? counts, CancellationToken ct)
    {
        var missing = await MissingShiftCloseEntriesAsync(connection, tx, shift, counts, ct);
        if (missing.Count > 0)
            throw new ValidationAppException("validation.shift_close_entries_required",
                new Dictionary<string, string>
                {
                    ["missing"] = string.Join("\n", missing.Select(m => "- " + m))
                });
    }

    private static async Task<IReadOnlyList<string>> MissingShiftCloseEntriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, ShiftRow shift,
        IReadOnlyList<ShiftCashCountInput>? counts, CancellationToken ct)
    {
        var required = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT require_counted_cash_and_meter_reading_before_shift_close " +
            "FROM branches WHERE id = @branchId",
            new { branchId = shift.BranchId }, tx, cancellationToken: ct));
        if (!required) return [];

        var missing = new List<string>();
        foreach (var row in await QueryCashCountsAsync(connection, shift.Id, tx, ct))
        {
            if (!row.FollowInShift) continue;
            var entered = counts?.Any(c => c.TreasuryId == row.TreasuryId) == true
                          || row.CountedCash is not null;
            if (!entered)
                missing.Add($"النقد المعدود لخزينة «{row.TreasuryName}»");
        }

        var missingMeters = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT fa.code || ' — ' || fa.name_ar
            FROM fixed_assets fa
            WHERE fa.branch_id = @branchId AND fa.is_metered AND fa.status = 'ACTIVE'
              AND NOT EXISTS (SELECT 1 FROM asset_meter_readings r
                              WHERE r.asset_id = fa.id AND r.source = 'MANUAL'
                                AND r.created_at >= @openedAt)
            ORDER BY fa.code
            """, new { branchId = shift.BranchId, openedAt = shift.OpenedAt }, tx,
            cancellationToken: ct));
        missing.AddRange(missingMeters.Select(name => $"قراءة جهاز «{name}»"));
        return missing;
    }

    /// <summary>
    /// صافي حركة نقدية خزينة واحدة خلال الشفت (المرحّل + المسودات، أياً كانت طريقة الدفع):
    /// الإيصالات تُحسب بالإجمالي المحصَّل شاملاً عمولة العميل ومخصومًا منها عمولة مزود الخدمة،
    /// وتُخصم سندات الصرف والتحويلات الخارجة وتسليمات النقدية وسلف الموظفين المسددة نقدًا
    /// ودفعات المرتبات المصروفة من الخزينة (0309)،
    /// وتُضاف تسويات الحسابات الوسيطة (بطاقة/محفظة/شيك) إلى الخزينة (0219).
    /// هذه هي نفس الحركة المستخدمة في «النقد المتوقع» = أول المدة + حركة اليوم.
    /// <paramref name="countExpenseDocuments"/> = تُخصم مصروفات التشغيل من **مستندها** أياً كانت
    /// حالته (مسودة/مرحّل) ويُستبعد سند صرفها من مجموع السندات — فلا تتغيّر حركة الشفت عند
    /// ترحيل المصروف المتأخر ولا يحدث خصم مزدوج (تقرير الشفت والإغلاق والعدّ) — 0227.
    /// </summary>
    internal static async Task<decimal> TreasuryMovementAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId, Guid shiftId,
        DateTimeOffset openedAt, DateTimeOffset? until, CancellationToken ct,
        bool countExpenseDocuments = false) =>
        await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(CASE
                       WHEN v.treasury_id = @treasuryId AND v.is_shift_settlement
                            AND v.voucher_type = 'receipt'
                           THEN v.settlement_treasury_amount
                       WHEN v.treasury_id = @treasuryId AND v.is_shift_settlement
                            AND v.voucher_type = 'payment'
                           THEN -v.settlement_treasury_amount
                       WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'receipt'
                            AND EXISTS (SELECT 1 FROM customer_account_settlements bs
                                        WHERE bs.voucher_id = v.id)
                           -- الاسترداد للعميل يخفض النقد والتحصيل يرفعه (صافي حركة التسوية).
                           THEN COALESCE((SELECT SUM(CASE WHEN cl.direction = 'collect'
                                                         THEN cl.amount ELSE -cl.amount END)
                                          FROM customer_account_settlements bs
                                          JOIN customer_account_settlement_cash_lines cl
                                            ON cl.settlement_id = bs.id
                                          WHERE bs.voucher_id = v.id), -v.total_amount)
                       WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'receipt'
                           THEN v.total_amount - v.provider_fee_total
                       WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'payment'
                           THEN -v.total_amount
                       WHEN v.treasury_id = @treasuryId AND v.voucher_type = 'transfer'
                           THEN -(v.total_amount + v.fee_total)
                       WHEN v.to_treasury_id = @treasuryId AND v.voucher_type = 'transfer'
                           THEN v.total_amount
                       ELSE 0 END), 0)
                   -- تسليم النقدية للحساب الوسيط يخفض نقدية الخزينة في الشفت (0080)
                   - COALESCE((SELECT SUM(h.amount + h.commission_amount) FROM cash_handovers h
                               WHERE h.treasury_id = @treasuryId AND h.branch_id = @branchId
                                 AND (h.shift_id = @shiftId
                                      OR (h.shift_id IS NULL
                                          AND h.created_at >= @openedAt
                                          AND (@until::timestamptz IS NULL
                                               OR h.created_at <= @until::timestamptz)))), 0)
                   -- سلف الموظفين المسددة نقدًا من الخزينة (بلا حساب وسيط لطريقة الدفع).
                   - COALESCE((SELECT SUM(a.amount) FROM employee_advances a
                               WHERE a.treasury_id = @treasuryId AND a.branch_id = @branchId
                                 AND a.status = 'posted'
                                 AND NOT EXISTS (SELECT 1 FROM treasury_methods m
                                                 WHERE m.id = a.treasury_method_id
                                                   AND m.clearing_account_id IS NOT NULL)
                                 AND a.created_at >= @openedAt
                                 AND (@until::timestamptz IS NULL
                                      OR a.created_at <= @until::timestamptz)), 0)
                   -- دفعات مرتبات صُرفت من هذه الخزينة داخل الشفت (0309): تُخصم بنفس
                   -- ربط بوابة الشفت — القيد مربوط بالشفت (journal_entries.shift_id، وهو
                   -- ما تضبطه البوابة للنقدي) أو الدفعة بلا شفت داخل نافذة الشفت (غير
                   -- النقدي يُرحَّل فوراً بلا شفت). الخزينة تُحدد من payroll_payments.treasury_id
                   -- فكل خزينة تُخصم وحدها، والنقدي لا يُخلط بغيره.
                   - COALESCE((SELECT SUM(p.amount + p.transfer_fee)
                               FROM payroll_payments p
                               JOIN journal_entries pe ON pe.id = p.journal_entry_id
                               WHERE p.treasury_id = @treasuryId
                                 AND pe.branch_id = @branchId
                                 AND p.status = 'paid'
                                 AND (pe.shift_id = @shiftId
                                      OR (pe.shift_id IS NULL
                                          AND p.created_at >= @openedAt
                                          AND (@until::timestamptz IS NULL
                                               OR p.created_at <= @until::timestamptz)))), 0)
                   -- تسوية حساب وسيط إلى الخزينة (بطاقة/محفظة/شيك): تزيد النقد أو تنقصه (0219).
                   -- التسوية المربوطة بالشفت تُحسب دائمًا حتى لو أُنشئت بعد إغلاقه (تسوية شفت أمس).
                   + COALESCE((SELECT SUM(cs.amount) FROM treasury_clearing_settlements cs
                               WHERE cs.treasury_id = @treasuryId
                                 AND cs.branch_id = @branchId
                                 AND (cs.shift_id = @shiftId
                                      OR (cs.shift_id IS NULL
                                          AND cs.created_at >= @openedAt
                                          AND (@until::timestamptz IS NULL
                                               OR cs.created_at <= @until::timestamptz)))), 0)
                   -- مصروفات تشغيلية: تُخصم من **مستندها** أياً كانت حالته (مسودة/مرحّل) عندما
                   -- يُطلب countExpenseDocuments (تقرير/إغلاق/عدّ) — ويُستبعد سند صرفها من
                   -- مجموع السندات أدناه فلا خصم مزدوج ولا اختفاء عند الترحيل المتأخر (0227).
                   -- وغير المطلوب: لا تُخصم هنا (حارس الصرف يخصم المسودات بنفسه) فلا ازدواج.
                   - CASE WHEN @countExpenseDocuments THEN
                         COALESCE((SELECT SUM(o.total_amount)
                                   FROM operating_expenses o
                                   LEFT JOIN vouchers ov ON ov.id = o.voucher_id
                                   WHERE o.treasury_id = @treasuryId AND o.branch_id = @branchId
                                     AND (
                                          -- (٠) مصروف فائت مربوط بهذا الشفت صراحةً (0380).
                                          o.shift_id = @shiftId
                                          -- (١) أُنشئ داخل نافذة هذا الشفت ⇒ يُحسب فيه دائمًا.
                                          OR (o.shift_id IS NULL AND o.created_at >= @openedAt
                                           AND (@until::timestamptz IS NULL
                                                OR o.created_at <= @until::timestamptz))
                                          -- (٢) سُدّد داخل نافذة هذا الشفت ولم يكن منشأه داخل شفت
                                          -- آخر (منعًا لخصمه مرتين في شفتين) — ترحيل متأخر.
                                          OR (ov.created_at >= @openedAt
                                              AND (@until::timestamptz IS NULL
                                                   OR ov.created_at <= @until::timestamptz)
                                              AND NOT EXISTS (
                                                  SELECT 1 FROM cashier_shifts s2
                                                  WHERE s2.branch_id = o.branch_id
                                                    AND s2.id <> @shiftId
                                                    AND o.created_at >= s2.opened_at
                                                    AND (s2.closed_at IS NULL
                                                         OR o.created_at <= s2.closed_at)))
                                     )), 0)
                         ELSE 0 END
            FROM vouchers v
            -- الخزينة قد تكون خزينة شركة مشتركة: تُحسب حركة فرع الشفت فقط — 0216.
            WHERE v.branch_id = @branchId AND v.status <> 'cancelled'
              -- سند صرف المصروف التشغيلي يُستبعد عند احتساب المستند نفسه (0227).
              AND (NOT @countExpenseDocuments
                   OR NOT EXISTS (SELECT 1 FROM operating_expenses o WHERE o.voucher_id = v.id))
              AND ((v.created_at >= @openedAt
                    AND (@until::timestamptz IS NULL
                         OR v.created_at <= @until::timestamptz)
                    -- سند مربوط بشفت آخر لا يدخل حركة هذا الشفت ولو أُنشئ
                    -- أثناءه: ترحيل مصروفات شفت سابق عند اعتماد مراجعته ينشئ
                    -- سند صرفه بتوقيت الاعتماد، والنقد خرج واتعدّ في شفته
                    -- الأصلي فخصمه هنا خصم مزدوج من متاح الشفت المفتوح.
                    AND (v.shift_id IS NULL OR v.shift_id = @shiftId))
                   -- عكس/معدّل تعديل إيصال POS أثناء مراجعة هذا الشفت:
                   -- أُنشئ بعد إغلاقه ومربوط به، فيدخل حركته حتى يعكس
                   -- المتوقع والفرق الرقم المعدَّل لا الأصلي.
                   OR (v.shift_id = @shiftId
                       AND (v.receipt_type IN ('REVERSAL', 'ADJUSTED')
                            -- سند صرف فائت أُنشئ بعد الإغلاق ومربوط
                            -- بالشفت (0380) يدخل حركته.
                            OR (v.voucher_type = 'payment'
                                AND @until::timestamptz IS NOT NULL
                                AND v.created_at > @until::timestamptz)
                            -- تحصيل حجز/تنفيذ فائت مربوط بالشفت (0381) يدخل حركته.
                            OR (v.voucher_type = 'receipt'
                                AND @until::timestamptz IS NOT NULL
                                AND v.created_at > @until::timestamptz
                                AND EXISTS (SELECT 1 FROM booking_payments bp
                                            JOIN bookings mb ON mb.id = bp.booking_id
                                            WHERE bp.voucher_id = v.id
                                              AND (mb.shift_id = @shiftId
                                 OR EXISTS (SELECT 1 FROM booking_executions be
                                            WHERE be.booking_id = mb.id
                                              AND be.shift_id = @shiftId)))))))
              AND (v.treasury_id = @treasuryId OR v.to_treasury_id = @treasuryId)
            """, new { treasuryId, branchId, shiftId, openedAt, until,
                countExpenseDocuments }, tx, cancellationToken: ct));


    /// <summary>عدّ النقدية لكل خزينة في الشفت.</summary>
    private static async Task<IReadOnlyList<ShiftCashCount>> QueryCashCountsAsync(
        NpgsqlConnection connection, Guid shiftId, NpgsqlTransaction? tx,
        CancellationToken ct, bool includePayrollOnly = false) =>
        (await connection.QueryAsync<ShiftCashCount>(new CommandDefinition("""
            SELECT c.id AS Id, c.shift_id AS ShiftId, c.treasury_id AS TreasuryId,
                   t.code AS TreasuryCode, t.name_ar AS TreasuryName,
                   t.treasury_type AS TreasuryType, t.follow_in_shift AS FollowInShift,
                   c.opening_cash AS OpeningCash,
                   c.expected_cash AS ExpectedCash, c.counted_cash AS CountedCash,
                   c.variance AS Variance, c.status AS Status
            FROM shift_cash_counts c
            JOIN treasuries t ON t.id = c.treasury_id
            WHERE c.shift_id = @shiftId
              AND (@includePayrollOnly OR NOT t.payroll_only)
            ORDER BY t.code
            """, new { shiftId, includePayrollOnly }, tx, cancellationToken: ct))).ToList();

    /// <summary>تحديث القراءة الفعلية لعداد جهاز مع تسجيل قراءة في سجل العدّاد — 0078.</summary>
    public async Task<bool> SetMeterReadingAsync(Guid assetId, decimal value, Guid userId,
        CancellationToken ct = default)
    {
        if (value < 0) throw new ValidationAppException("validation.meter_units_required");
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var updated = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE fixed_assets SET current_meter_value = @value, updated_by = @userId " +
            "WHERE id = @assetId AND is_metered", new { assetId, value, userId }, tx,
            cancellationToken: ct));
        if (updated == 0) { await tx.RollbackAsync(ct); return false; }
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO asset_meter_readings (asset_id, value, delta, source, created_by)
            VALUES (@assetId, @value, 0, 'MANUAL', @userId)
            """, new { assetId, value, userId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>حفظ ملاحظات الشفت لتظهر في العرض والإغلاق كل مرة — 0078.</summary>
    public async Task<bool> SaveShiftNotesAsync(Guid shiftId, string? notes,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE cashier_shifts SET notes = @notes WHERE id = @shiftId",
            new { shiftId, notes }, cancellationToken: ct)) > 0;
    }

}
