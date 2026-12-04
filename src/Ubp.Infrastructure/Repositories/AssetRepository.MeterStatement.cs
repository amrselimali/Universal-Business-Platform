using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class AssetRepository
{
    /// <summary>
    /// كل قراءات العدّاد حتى تاريخ معيّن (تصاعديًا) لحساب بداية المدة والرصيد.
    /// حركة التنفيذ تُنسب إلى **يوم الشفت** الذي تنتمي إليه (opened_at) — فمستند معدّل أُنشئ اليوم
    /// لشفت يوم 29 يظهر يوم 29، وكذلك التنفيذ المسجّل أثناء انتظار المراجعة — ولا إلى تاريخ ترحيلها
    /// أو اعتماد مراجعتها. وبلا شفت (ترحيل فوري) تُستخدم لحظة التسجيل — 0221.
    /// </summary>
    public async Task<IReadOnlyList<AssetMeterReading>> ListReadingsUpToAsync(Guid assetId,
        DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterReading>(new CommandDefinition("""
            SELECT r.id AS Id, r.asset_id AS AssetId,
                   COALESCE(sh.opened_at, be.created_at, r.reading_at) AS ReadingAt,
                   r.value AS Value, r.delta AS Delta, r.source AS Source, r.note AS Note
            FROM asset_meter_readings r
            LEFT JOIN booking_execution_lines el ON el.id = r.source_line_id
            LEFT JOIN booking_executions be ON be.id = el.execution_id
            LEFT JOIN cashier_shifts sh ON sh.id = be.shift_id
            WHERE r.asset_id = @assetId
              AND COALESCE(sh.opened_at, be.created_at, r.reading_at) < @to
            ORDER BY COALESCE(sh.opened_at, be.created_at, r.reading_at)
            """, new { assetId, to }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>تسويات العدّاد حتى تاريخ معيّن (تصاعديًا).</summary>
    public async Task<IReadOnlyList<AssetMeterAdjustment>> ListAdjustmentsUpToAsync(Guid assetId,
        DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterAdjustment>(new CommandDefinition("""
            SELECT id AS Id, asset_id AS AssetId, adjusted_at AS AdjustedAt, units AS Units,
                   note AS Note, created_at AS CreatedAt
            FROM asset_meter_adjustments
            WHERE asset_id = @assetId AND adjusted_at < @to
            ORDER BY adjusted_at
            """, new { assetId, to }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// استهلاك العدّاد من تنفيذات **مسودة** حتى تاريخ معيّن (تصاعديًا) — 0221: المسودة لا تُنشئ
    /// قراءة عدّاد إلا عند الترحيل، فتُحسب هنا مع المرحّل في كشف المتابعة، وبتاريخ **يوم الشفت**
    /// الذي تنتمي إليه (أو لحظة التسجيل إن لم يكن لها شفت) لا بتاريخ اعتماد المراجعة.
    /// </summary>
    public async Task<IReadOnlyList<AssetMeterDraftUsage>> ListDraftUsagesUpToAsync(Guid assetId,
        DateTime to, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterDraftUsage>(new CommandDefinition("""
            SELECT COALESCE(sh.opened_at, be.created_at) AS At, el.meter_units AS Units,
                   be.doc_no AS DocNo, i.name_ar AS ItemName
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            LEFT JOIN cashier_shifts sh ON sh.id = be.shift_id
            LEFT JOIN items i ON i.id = el.item_id
            WHERE el.metered_asset_id = @assetId
              AND be.status = 'draft' AND NOT be.is_reversed
              AND COALESCE(sh.opened_at, be.created_at) < @to
            ORDER BY COALESCE(sh.opened_at, be.created_at)
            """, new { assetId, to }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// إضافة تسوية عدّاد (وحدات +/- وملاحظة)، مع **تحميل الفرق** على موظف (الافتراضي
    /// `employee_penalties` — 12.2) أو حساب من الشجرة بسعر وحدة، وإنشاء قيد «meter_adjustment»
    /// (مدين حساب التحميل / دائن الإيرادات، أو العكس عند الوحدات السالبة) — 0230.
    /// </summary>
    public async Task<AssetMeterAdjustment> AddAdjustmentAsync(AssetMeterAdjustmentInput input,
        Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var asset = await connection.QuerySingleOrDefaultAsync<(Guid Id, Guid? BranchId, string Code)>(
            new CommandDefinition("SELECT id, branch_id, code FROM fixed_assets WHERE id = @id",
                new { id = input.AssetId }, tx, cancellationToken: ct));
        if (asset.Id == Guid.Empty) throw new NotFoundAppException();

        Guid? chargeAccount = null;
        if (input.ChargeType == MeterAdjustmentChargeTypes.Employee)
        {
            if (input.EmployeeId is not { } employeeId)
                throw new ValidationAppException("validation.required_fields");
            // 12.2: التحميل على موظف يرحَّل على الافتراضي employee_penalties لا على حساب علاجه.
            var employeeActive = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM employees WHERE id = @id AND is_active)",
                new { id = employeeId }, tx, cancellationToken: ct));
            if (!employeeActive)
                throw new ValidationAppException("validation.required_fields");
            chargeAccount = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT account_id FROM posting_defaults
                WHERE setting_key = @key AND account_id IS NOT NULL
                """, new { key = PostingKeys.EmployeePenalties }, tx, cancellationToken: ct))
                ?? throw new ValidationAppException("validation.posting_account_missing",
                    new Dictionary<string, string>
                    { ["key"] = PostingKeys.EmployeePenalties, ["module"] = "assets" });
        }
        else if (input.ChargeType == MeterAdjustmentChargeTypes.Account)
        {
            chargeAccount = input.AccountId
                            ?? throw new ValidationAppException("validation.required_fields");
            var postable = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM accounts WHERE id = @id AND is_active AND NOT is_group)",
                new { id = chargeAccount }, tx, cancellationToken: ct));
            if (!postable)
                throw new ValidationAppException("validation.expense_account_not_postable");
        }

        var total = input.TotalAmount;

        // تسوية فرق شفت (0231): سطر واحد لكل (شفت، أصل)؛ التعديل يُحدِّث نفس التسوية ما دام
        // قيدها **مسودة**، وبعد الترحيل تُرفض التعديلات.
        AssetMeterAdjustment? existing = null;
        if (input.ShiftId is { } shiftIdValue)
        {
            existing = await LoadShiftAdjustmentAsync(connection, tx, shiftIdValue, input.AssetId,
                ct, input.EmployeeId);
            if (existing is { EntryStatus: "posted" })
                throw new ValidationAppException("validation.shift_meter_adjustment_posted");
            if (existing?.JournalEntryId is { } oldEntryId)
                await DeleteDraftEntryAsync(connection, tx, oldEntryId, ct);
        }

        var id = existing?.Id ?? Guid.CreateVersion7();
        Guid? entryId = null;
        var entryStatus = "posted";
        if (total > 0 && chargeAccount is not null)
        {
            // الفرع من الأصل، وإلا من فرع الموظف (للأصول المشتركة) — وإلا خطأ واضح.
            Guid? entryBranch = asset.BranchId;
            if (entryBranch is null && input.EmployeeId is { } chargedEmployee)
                entryBranch = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                    "SELECT branch_id FROM employees WHERE id = @id",
                    new { id = chargedEmployee }, tx, cancellationToken: ct));
            if (entryBranch is null || entryBranch == Guid.Empty)
                throw new ValidationAppException("validation.branch_required");

            entryId = await PostMeterAdjustmentEntryAsync(connection, tx, entryBranch.Value,
                asset.Code, input, id, chargeAccount.Value, total, userId, ct);

            // سلوك الشفت (0220/0231): الشفت المحدد في التسوية (تسوية فرق شفت) أو الشفت المفتوح /
            // المغلق المنتظر للفرع ⇒ يبقى القيد **مسودة** ويُعتمد مع اعتماد المراجعة، وبلا شفت ⇒ فوري.
            var deferred = await DeferOrPostAsync(connection, tx, entryBranch.Value, input.ShiftId,
                entryId.Value, userId, ct);
            entryStatus = deferred ? "draft" : "posted";
        }

        var accountIdValue = chargeAccount ?? input.AccountId;
        var adjustedAt = input.AdjustedAt.Date.AddHours(12);
        if (existing is null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO asset_meter_adjustments
                    (id, asset_id, adjusted_at, units, note, created_by, charge_type, employee_id,
                     account_id, unit_price, total_amount, journal_entry_id, shift_id, source)
                VALUES (@id, @assetId, @adjustedAt, @units, @note, @userId, @chargeType,
                        @employeeId, @accountId, @unitPrice, @total, @entryId, @shiftId, @source)
                """, new
            {
                id, assetId = input.AssetId, adjustedAt, units = input.Units, note = input.Note,
                userId, chargeType = input.ChargeType, employeeId = input.EmployeeId,
                // يُخزَّن **حساب التحميل الفعلي** دائمًا (الافتراضي employee_penalties عند التحميل على موظف) — 0230.
                accountId = accountIdValue, unitPrice = input.UnitPrice, total, entryId,
                shiftId = input.ShiftId, source = input.Source
            }, tx, cancellationToken: ct));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE asset_meter_adjustments
                SET adjusted_at = @adjustedAt, units = @units, note = @note,
                    charge_type = @chargeType, employee_id = @employeeId, account_id = @accountId,
                    unit_price = @unitPrice, total_amount = @total, journal_entry_id = @entryId,
                    source = @source
                WHERE id = @id
                """, new
            {
                id, adjustedAt, units = input.Units, note = input.Note,
                chargeType = input.ChargeType, employeeId = input.EmployeeId,
                accountId = accountIdValue, unitPrice = input.UnitPrice, total, entryId,
                source = input.Source
            }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return new AssetMeterAdjustment
        {
            Id = id, AssetId = input.AssetId, AdjustedAt = new DateTimeOffset(adjustedAt),
            Units = input.Units, Note = input.Note, ChargeType = input.ChargeType,
            EmployeeId = input.EmployeeId, AccountId = accountIdValue,
            UnitPrice = input.UnitPrice, TotalAmount = total, JournalEntryId = entryId,
            EntryStatus = entryStatus, ShiftId = input.ShiftId, Source = input.Source,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    /// <summary>تسوية الشفت القائمة لهذا الأصل (إن وُجدت) مع حالة قيدها — 0231.</summary>
    private static async Task<AssetMeterAdjustment?> LoadShiftAdjustmentAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid shiftId, Guid assetId,
        CancellationToken ct, Guid? employeeId = null)
    {
        var rows = await connection.QueryAsync<(Guid Id, decimal Units, string? Note,
            string? ChargeType, Guid? EmployeeId, Guid? AccountId, decimal UnitPrice,
            decimal TotalAmount, Guid? JournalEntryId, string? EntryStatus)>(
            new CommandDefinition("""
                SELECT a.id, a.units, a.note, a.charge_type, a.employee_id, a.account_id,
                       a.unit_price, a.total_amount, a.journal_entry_id, e.status AS entry_status
                FROM asset_meter_adjustments a
                LEFT JOIN journal_entries e ON e.id = a.journal_entry_id
                WHERE a.shift_id = @shiftId AND a.asset_id = @assetId
                  AND (@employeeId::uuid IS NULL OR a.employee_id = @employeeId)
                FOR UPDATE OF a
                """, new { shiftId, assetId, employeeId }, tx, cancellationToken: ct));
        var row = rows.FirstOrDefault();
        if (row.Id == Guid.Empty) return null;
        return new AssetMeterAdjustment
        {
            Id = row.Id, AssetId = assetId, Units = row.Units, Note = row.Note,
            ChargeType = row.ChargeType ?? MeterAdjustmentChargeTypes.None,
            EmployeeId = row.EmployeeId, AccountId = row.AccountId, UnitPrice = row.UnitPrice,
            TotalAmount = row.TotalAmount, JournalEntryId = row.JournalEntryId,
            EntryStatus = row.EntryStatus ?? "posted", ShiftId = shiftId,
            Source = MeterAdjustmentSources.Shift
        };
    }

    /// <summary>حذف قيد مسودة قديم (سطوره ثم رأسه) عند تعديل تسوية شفت — 0231.</summary>
    private static async Task DeleteDraftEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, CancellationToken ct)
    {
        var draft = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM journal_entries WHERE id = @id AND status = 'draft')",
            new { id = entryId }, tx, cancellationToken: ct));
        if (!draft) return;
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM journal_entry_lines WHERE entry_id = @id", new { id = entryId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM journal_entries WHERE id = @id AND status = 'draft'",
            new { id = entryId }, tx, cancellationToken: ct));
    }

    /// <summary>
    /// ربط القيد بالشفت (مسودة تُعتمد مع اعتماد المراجعة) أو ترحيله فورًا إن لم يكن هناك شفت
    /// قابل للتأجيل. يُعيد true إذا أُجِّل — 0230/0231.
    /// </summary>
    private static async Task<bool> DeferOrPostAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid? explicitShiftId, Guid entryId, Guid userId,
        CancellationToken ct)
    {
        if (explicitShiftId is { } shiftId)
        {
            var canDefer = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM cashier_shifts
                               WHERE id = @id
                                 AND (status = 'open'
                                      OR (status = 'closed' AND review_status = 'pending')))
                """, new { id = shiftId }, tx, cancellationToken: ct));
            if (canDefer)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE journal_entries SET shift_id = @shiftId
                    WHERE id = @entryId AND status = 'draft'
                    """, new { shiftId, entryId }, tx, cancellationToken: ct));
                return true;
            }
        }
        else if (await ShiftPostingGate.TryDeferAsync(connection, tx, branchId, entryId, ct,
                     includeAwaitingReview: true))
        {
            return true;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        return false;
    }

    /// <summary>قيد تسوية العدّاد: مدين حساب التحميل / دائن الإيرادات (والعكس للوحدات السالبة).</summary>
    private static async Task<Guid> PostMeterAdjustmentEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? branchId, string assetCode, AssetMeterAdjustmentInput input,
        Guid adjustmentId, Guid chargeAccount, decimal total, Guid userId, CancellationToken ct)
    {
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var revenue = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT account_id FROM posting_defaults
            WHERE setting_key = @key AND account_id IS NOT NULL
            """, new { key = PostingKeys.MeterAdjustmentRevenue }, tx, cancellationToken: ct))
            ?? await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT account_id FROM posting_defaults
                WHERE setting_key = @key AND account_id IS NOT NULL
                """, new { key = PostingKeys.SalesRevenue }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.MeterAdjustmentRevenue, ["module"] = "assets" });

        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries (id, journal_id, branch_id, entry_date, reference,
                description, status, source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId::uuid, @date, @reference, @description, 'draft',
                    'meter_adjustment', @sourceId, @total, @total, @userId)
            """, new
        {
            entryId, journalId, branchId, date = input.AdjustedAt.Date,
            reference = "MTR-" + assetCode,
            description = $"تسوية عدّاد {assetCode}" +
                          (string.IsNullOrWhiteSpace(input.Note) ? "" : $" — {input.Note}"),
            sourceId = adjustmentId, total, userId
        }, tx, cancellationToken: ct));

        // اتجاه القيد ثابت مهما كانت إشارة التسوية (0231): مدين **حساب التحميل** (الافتراضي
        // employee_penalties عند التحميل على موظف، أو الحساب المختار) / دائن **إيرادات تسويات العدادات** — بالمبلغ المطلق.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                debit, credit, supplier_id, cost_center_id, branch_id, entry_date)
            VALUES (@line1, @entryId, 1, @chargeAccount, @desc, @amount, 0, NULL, NULL,
                    @branchId::uuid, @date),
                   (@line2, @entryId, 2, @revenueAccount, @desc, 0, @amount, NULL, NULL,
                    @branchId::uuid, @date)
            """, new
        {
            line1 = Guid.CreateVersion7(), line2 = Guid.CreateVersion7(), entryId,
            chargeAccount, revenueAccount = revenue, amount = total, branchId,
            date = input.AdjustedAt.Date, desc = $"تسوية عدّاد {assetCode}"
        }, tx, cancellationToken: ct));

        // لا يُرحَّل هنا: الترحيل يقرره استدعاء بوابة الشفت (مسودة على الشفت أو ترحيل فوري) — 0230.
        return entryId;
    }
}
