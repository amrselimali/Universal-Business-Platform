using Dapper;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إصلاحات تعديل إيصال التحصيل: سقف التخصيص عند صافي السند (حجوزات
/// وفواتير معاً)، حارس الخزينة عند التعديل، تجديد حالة السداد
/// والمستحق ورصيد العميلة أثناء المراجعة فقط، إعادة حساب الدكتور
/// الخارجي، ترتيب اعتماد المراجعة، وأداة إصلاح الحالات القائمة
/// بالمعاينة وبصلاحية مستقلة — بلا مساس بشفت معتمد نهائياً.
/// </summary>
public sealed class ReceiptAllocationEditFixTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public ReceiptAllocationEditFixTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid ShiftId, Guid TreasuryId,
        Guid MethodId, Guid CustomerId, Guid BookingId, Guid InvoiceId,
        Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix, decimal collectionPercent = 0,
        decimal providerPercent = 0, bool openShift = true)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var settings = _db.AccountingSettings();
        await settings.SetDefaultAsync(actor, PostingKeys.CustomerAdvances,
            chart["1110"].Id);
        await settings.SetDefaultAsync(actor, PostingKeys.CashOverShort,
            chart["5490"].Id);
        await settings.SetDefaultAsync(actor, PostingKeys.EmployeePenalties,
            chart["5490"].Id);
        var branch = await _db.CreateBranchAsync("RAF-B-" + suffix,
            "فرع إصلاح تخصيص " + suffix);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput
            { Code = "RAF-C-" + suffix, NameAr = "زينب إصلاح تخصيص " + suffix });
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "RAF-T-" + suffix,
            NameAr = "خزينة إصلاح تخصيص " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            CollectionFeePercent = collectionPercent,
            CollectionFeeAccountId = chart["5490"].Id,
            ProviderFeePercent = providerPercent,
            ProviderFeeAccountId = chart["5420"].Id
        }, actor.UserId);
        var methodId = (await _db.TreasuryRepo.ListMethodsAsync(treasuryId)).First().Id;
        var shiftId = Guid.Empty;
        if (openShift)
            shiftId = (await _db.TreasuryService().OpenShiftAsync(actor,
                new ShiftInput { BranchId = branch, NormalShift = true })).Id;
        var bookingId = Guid.CreateVersion7();
        var invoiceId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                total_amount, doc_no)
            VALUES (@id, @branch, current_date, 'confirmed', @customer, 5000, @docNo)
            """, new { id = bookingId, branch, customer = customer.Id,
                docNo = "BK-RAF-" + suffix });
        await SqlAsync("""
            INSERT INTO commercial_documents (id, branch_id, doc_date, doc_type,
                customer_id, status, total, doc_no)
            VALUES (@id, @branch, current_date, 'sales_invoice', @customer,
                    'posted', 5000, @docNo)
            """, new { id = invoiceId, branch, customer = customer.Id,
                docNo = "INV-RAF-" + suffix });
        return new Fixture(branch, shiftId, treasuryId, methodId, customer.Id,
            bookingId, invoiceId, chart);
    }

    private async Task<(Guid VoucherId, Guid LineId)> SeedVoucherAsync(Fixture f,
        decimal total, decimal fee, decimal providerFee, decimal bookingAllocation,
        decimal invoiceAllocation, string status = "draft", Guid? shiftId = null,
        string receiptType = "ORIGINAL")
    {
        var actor = await _db.AdminActorAsync();
        var voucherId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO vouchers (id, branch_id, doc_date, doc_no, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, fee_total,
                provider_fee_total, shift_id, receipt_type, created_by)
            VALUES (@id, @branch, current_date, @docNo, 'draft', 'receipt', 'C',
                    @customer, 'زينب', @treasury, @total, @fee, @providerFee,
                    @shift, @receiptType, @user)
            """, new { id = voucherId, branch = f.Branch,
                docNo = "RCV-RAF-" + voucherId.ToString("N")[^8..],
                customer = f.CustomerId, treasury = f.TreasuryId, total, fee,
                providerFee, shift = shiftId ?? (f.ShiftId == Guid.Empty
                    ? (Guid?)null : f.ShiftId), receiptType, user = actor.UserId });
        await SqlAsync("""
            INSERT INTO voucher_lines (id, voucher_id, line_no, treasury_method_id,
                amount, fee_amount)
            VALUES (@line, @voucher, 1, @method, @total, @fee)
            """, new { line = lineId, voucher = voucherId, method = f.MethodId,
                total, fee });
        if (status != "draft")
            await SqlAsync("UPDATE vouchers SET status = @status WHERE id = @id",
                new { status, id = voucherId });
        if (bookingAllocation > 0)
            await SqlAsync("""
                INSERT INTO booking_payments (booking_id, voucher_id, amount)
                VALUES (@booking, @voucher, @amount)
                """, new { booking = f.BookingId, voucher = voucherId,
                    amount = bookingAllocation });
        if (invoiceAllocation > 0)
        {
            await SqlAsync("""
                INSERT INTO document_allocations (source_voucher_id,
                    target_document_id, amount)
                VALUES (@voucher, @invoice, @amount)
                """, new { voucher = voucherId, invoice = f.InvoiceId,
                    amount = invoiceAllocation });
            await SqlAsync("""
                UPDATE commercial_documents
                SET allocated_total = allocated_total + @amount WHERE id = @invoice
                """, new { amount = invoiceAllocation, invoice = f.InvoiceId });
        }
        return (voucherId, lineId);
    }

    private static async Task SqlAsync(string sql, object args)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        await c.ExecuteAsync(sql, args);
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var c = new NpgsqlConnection(TestDb.AdminConnection);
        await c.OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, args);
    }

    private static Task<decimal> AllocatedAsync(Guid voucherId) =>
        ScalarAsync<decimal>("""
            SELECT COALESCE((SELECT SUM(amount) FROM booking_payments
                             WHERE voucher_id = @id), 0)
                 + COALESCE((SELECT SUM(amount) FROM document_allocations
                             WHERE source_voucher_id = @id), 0)
            """, new { id = voucherId });

    [Fact]
    public async Task Shift_edit_caps_allocation_at_voucher_net_zainab_case()
    {
        var actor = await _db.AdminActorAsync();
        // عمولة عميلة 1%: إيصال 1,200 عمولته 11.88 وصافيه 1,188.12،
        // وتخصيصه القائم 1,993.49 (حجز 1,500 + فاتورة 493.49).
        var f = await SetupAsync("1", collectionPercent: 1m);
        var (voucherId, lineId) = await SeedVoucherAsync(f, 1200m, 11.88m, 0m,
            1500m, 493.49m);
        Assert.Equal(1993.49m, await AllocatedAsync(voucherId));

        // الحفظ بلا تغيير الرقم نفسه ينزّل التخصيص لسقف الصافي.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineId, Field = "amount", NewValue = "1200"
        });

        Assert.Equal(1188.12m, await AllocatedAsync(voucherId));
        var invoiceAllocated = await ScalarAsync<decimal>(
            "SELECT allocated_total FROM commercial_documents WHERE id = @id",
            new { id = f.InvoiceId });
        var invoiceAllocation = await ScalarAsync<decimal>("""
            SELECT amount FROM document_allocations
            WHERE source_voucher_id = @voucher AND target_document_id = @invoice
            """, new { voucher = voucherId, invoice = f.InvoiceId });
        Assert.Equal(invoiceAllocation, invoiceAllocated);
        Assert.True(invoiceAllocation < 493.49m);
    }

    [Fact]
    public async Task Shift_edit_guard_rejects_receipt_cut_beyond_available()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        var (voucherId, lineId) = await SeedVoucherAsync(f, 1000m, 0m, 0m,
            1000m, 0m);
        // مصروف مسودة 900 يحجز النقد: المتاح 100 فقط.
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "RAF-SP-2", NameAr = "مورد حارس" });
        await SqlAsync("""
            INSERT INTO operating_expenses (id, branch_id, doc_date, supplier_id,
                status, total_amount, treasury_id, treasury_method_id)
            VALUES (@id, @branch, current_date, @supplier, 'DRAFT', 900, @treasury,
                    @method)
            """, new { id = Guid.CreateVersion7(), branch = f.Branch,
                supplier = supplier.Id, treasury = f.TreasuryId, method = f.MethodId });

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
            {
                ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
                LineId = lineId, Field = "amount", NewValue = "500"
            }));
        Assert.Equal("validation.expense_treasury_balance", error.Code);
        Assert.Equal(1000m, await ScalarAsync<decimal>(
            "SELECT total_amount FROM vouchers WHERE id = @id",
            new { id = voucherId }));
        Assert.Equal(1000m, await AllocatedAsync(voucherId));

        // تخفيض داخل المتاح يمرّ.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineId, Field = "amount", NewValue = "950"
        });
        Assert.Equal(950m, await AllocatedAsync(voucherId));
    }

    [Fact]
    public async Task Pending_review_edit_refreshes_paid_status_due_and_wallet()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("3");
        var warehouse = await _db.CreateWarehouseAsync("RAF-W-3", "مخزن مراجعة",
            f.Branch);
        var item = await _db.CreateItemAsync("RAF-IT-3", "خدمة مراجعة");
        await SqlAsync(
            "UPDATE items SET item_type='SERVICE', execution_mode='direct' WHERE id=@id",
            new { id = item.Id });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = f.Branch, BookingDate = DateTime.Today,
            CustomerId = f.CustomerId,
            Lines = { new BookingLineInput { ItemId = item.Id,
                UnitId = item.BaseUnitId, WarehouseId = warehouse,
                Quantity = 1, UnitPrice = 1000 } }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);
        var bookingLine = (await _db.BookingService().GetAsync(actor, booking.Id))
            .Lines.Single();
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = bookingLine.Id, Quantity = 1 });

        // إيصال 1,000 مخصص على الحجز المنفذ: مسدد بالكامل عند الإغلاق.
        var voucherId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO vouchers (id, branch_id, doc_date, doc_no, status, voucher_type,
                party_type, party_id, party_name, treasury_id, total_amount, fee_total,
                provider_fee_total, shift_id, created_by)
            VALUES (@id, @branch, current_date, 'RCV-RAF-3', 'draft', 'receipt', 'C',
                    @customer, 'زينب', @treasury, 1000, 0, 0, @shift, @user)
            """, new { id = voucherId, branch = f.Branch, customer = f.CustomerId,
                treasury = f.TreasuryId, shift = f.ShiftId, user = actor.UserId });
        await SqlAsync("""
            INSERT INTO voucher_lines (id, voucher_id, line_no, treasury_method_id,
                amount, fee_amount)
            VALUES (@line, @voucher, 1, @method, 1000, 0)
            """, new { line = lineId, voucher = voucherId, method = f.MethodId });
        await SqlAsync("""
            INSERT INTO booking_payments (booking_id, voucher_id, amount)
            VALUES (@booking, @voucher, 1000)
            """, new { booking = booking.Id, voucher = voucherId });

        var treasury = _db.TreasuryService();
        await treasury.CloseShiftAsync(actor, f.ShiftId,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 1000 } });
        var closed = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal("close", closed.SnapshotSource);
        Assert.DoesNotContain(closed.Lines, l => l.IsUnpaid);
        var walletAtClose = await treasury.GetShiftCustomerBalanceAsync(actor,
            f.ShiftId, f.CustomerId);
        Assert.Equal(0m, walletAtClose!.TotalUnpaidAmount);

        // تعديل الإيصال 1,000 ← 400 أثناء المراجعة فقط.
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", DocId = voucherId,
            LineId = lineId, Field = "amount", NewValue = "400"
        });

        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal("review_edit", report.SnapshotSource);
        Assert.Equal(400m, report.CollectionsTotal);
        Assert.Contains(report.Lines, l => l.IsUnpaid && l.DueAmount == 600m);
        Assert.Contains(report.UnpaidServices, u => u.DueAmount == 600m);
        var wallet = await treasury.GetShiftCustomerBalanceAsync(actor, f.ShiftId,
            f.CustomerId);
        Assert.Equal(600m, wallet!.TotalUnpaidAmount);
        Assert.Equal(CustomerBalanceSources.ReviewEditSnapshot, wallet.Source);
        Assert.Equal(600m, await ScalarAsync<decimal>("""
            SELECT due_amount FROM shift_service_status WHERE shift_id = @id
            """, new { id = f.ShiftId }));
    }

    [Fact]
    public async Task Review_adjustment_applies_before_variance_and_aggregated_fees()
    {
        var actor = await _db.AdminActorAsync();
        // 1,000 عمولة عميلة 10 ومزود 15؛ تعديل مراجعة إلى 2,000.
        var f = await SetupAsync("4", collectionPercent: 100m / 99m,
            providerPercent: 1.5m);
        var (voucherId, lineId) = await SeedVoucherAsync(f, 1000m, 10m, 15m,
            990m, 0m);
        var treasury = _db.TreasuryService();
        // المعدود 985 = حركة الإيصال الأصلي (1,000 − عمولة مزود 15).
        await treasury.CloseShiftAsync(actor, f.ShiftId,
            new List<ShiftCashCountInput>
            { new() { TreasuryId = f.TreasuryId, CountedCash = 985 } });

        var adjustments = new ReviewAdjustmentRepository(_db.Factory);
        await adjustments.RecordAsync(new ReviewAdjustmentInput
        {
            ShiftId = f.ShiftId, EntityType = "voucher", EntityId = voucherId,
            LineId = lineId, Field = ReviewAdjustmentRules.Amount,
            NewValue = "2000", Note = "تصحيح مبلغ التحصيل"
        }, actor.UserId);

        await treasury.ReviewShiftAsync(actor, f.ShiftId);

        // العمولتان والتخصيص على الرقم المعدَّل.
        var voucher = await ScalarAsync<decimal>(
            "SELECT fee_total + provider_fee_total FROM vouchers WHERE id = @id",
            new { id = voucherId });
        Assert.Equal(50m, voucher); // 20 + 30
        Assert.Equal(1980m, await AllocatedAsync(voucherId));
        // قيد فرق التعديل بصافي التحصيل: (2,000−20) − (1,000−10) = 990.
        Assert.Equal(990m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(total_debit), 0) FROM journal_entries
            WHERE source_type = 'review_adjustment' AND source_id = @id
            """, new { id = voucherId }));
        // فرق العدّ على الحركة المعدَّلة: متوقع 1,970 ومعدود 985 ⇒ عجز 985.
        Assert.Equal(985m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(total_debit), 0) FROM journal_entries
            WHERE source_type = 'cash_shift' AND description LIKE 'عجز%'
            """, new { }));
        // العمولتان المجمّعتان بالقيم الجديدة لا القديمة.
        Assert.Equal(20m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.credit - l.debit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.source_type = 'cash_shift' AND l.account_id = @id
              AND e.description LIKE 'عمولة تحصيل%'
            """, new { id = f.Chart["5490"].Id }));
        Assert.Equal(30m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.source_type = 'cash_shift' AND l.account_id = @id
              AND e.description LIKE 'عمولة مزود%'
            """, new { id = f.Chart["5420"].Id }));
        // لقطة الاعتماد على الأرقام المعدَّلة.
        var report = await treasury.GetShiftReportAsync(actor, f.ShiftId);
        Assert.Equal("review", report.SnapshotSource);
        Assert.Equal(2000m, report.CollectionsTotal);
    }

    private async Task<ActorContext> UserWithAsync(string suffix, Guid branch,
        params (string Screen, string Action)[] grants)
    {
        var userId = await _db.CreateUserAsync("raf-user-" + suffix,
            "Test-User!2026", new[] { branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "RAF-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var (screen, action) in grants)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions (role_id, screen_code, action_code,
                    is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 2)
                """, new { roleId, screen, action });
        PermissionService.InvalidateAll();
        return new ActorContext
        {
            UserId = userId, Username = "raf-user-" + suffix, Language = "ar",
            CurrentBranchId = branch, AllowedBranchIds = new[] { branch },
            AllBranchIds = new[] { branch }, TraceId = "test-trace"
        };
    }

    [Fact]
    public async Task Repair_preview_then_apply_with_own_permission_only()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("5", collectionPercent: 1m, openShift: false);
        // حالة زينب: تخصيص 1,993.49 على صافي 1,188.12 بلا شفت.
        var (voucherId, _) = await SeedVoucherAsync(f, 1200m, 11.88m, 0m,
            1500m, 493.49m, shiftId: null);
        // سند شفت مقفول معتمد نهائياً بنفس الخلل: يظهر ولا يُصلَح.
        var approvedShiftId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO cashier_shifts (id, branch_id, user_id, code, opened_at,
                closed_at, status, review_status)
            VALUES (@id, @branch, @user, 'SHIFT-RAF-5', now() - interval '2 days',
                    now() - interval '1 day', 'closed', 'reviewed')
            """, new { id = approvedShiftId, branch = f.Branch, user = actor.UserId });
        var (approvedVoucherId, _) = await SeedVoucherAsync(f, 1200m, 11.88m, 0m,
            1993.49m, 0m, shiftId: approvedShiftId);

        var treasury = _db.TreasuryService();
        // بلا الصلاحية المستقلة: السيرفر يرفض المعاينة والتنفيذ.
        var without = await UserWithAsync("5a", f.Branch,
            (ScreenCodes.TreasuryShifts, ActionCodes.View),
            (ScreenCodes.TreasuryShifts, ActionCodes.Approve));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            treasury.PreviewReceiptAllocationRepairAsync(without, f.Branch));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            treasury.ApplyReceiptAllocationRepairAsync(without, f.Branch,
                new[] { voucherId }));

        // بحاملها وحده: معاينة أولاً ثم تنفيذ المختار.
        var holder = await UserWithAsync("5b", f.Branch,
            (ScreenCodes.TreasuryShifts, ActionCodes.View),
            (ScreenCodes.TreasuryShifts, ActionCodes.RepairReceiptAllocations));
        var preview = await treasury.PreviewReceiptAllocationRepairAsync(holder,
            f.Branch);
        var row = Assert.Single(preview, r => r.VoucherId == voucherId);
        Assert.True(row.IsEligible);
        Assert.Equal(1188.12m, row.NetAmount);
        Assert.Equal(1993.49m, row.AllocatedBefore);
        Assert.Equal(1188.12m, row.AllocatedAfter);
        Assert.Equal(805.37m, row.ExcessAmount);
        Assert.Equal(2, row.Details.Count);
        var approvedRow = Assert.Single(preview,
            r => r.VoucherId == approvedVoucherId);
        Assert.False(approvedRow.IsEligible);
        Assert.Equal("approved_shift", approvedRow.ReasonCode);
        // المعاينة وحدها لا تغيّر شيئاً.
        Assert.Equal(1993.49m, await AllocatedAsync(voucherId));

        var result = await treasury.ApplyReceiptAllocationRepairAsync(holder,
            f.Branch, new[] { voucherId, approvedVoucherId });
        Assert.Equal(1, result.VouchersApplied);
        Assert.Equal(1, result.Exceptions);
        Assert.Equal(805.37m, result.ExcessRemoved);
        Assert.Equal(1188.12m, await AllocatedAsync(voucherId));
        // المعتمد نهائياً لم يُمسّ.
        Assert.Equal(1993.49m, await AllocatedAsync(approvedVoucherId));
        var after = await treasury.PreviewReceiptAllocationRepairAsync(holder,
            f.Branch);
        Assert.DoesNotContain(after, r => r.VoucherId == voucherId);
    }

    [Fact]
    public async Task Pos_receipt_edit_moves_booking_and_invoice_allocation_capped()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("6");
        var (voucherId, _) = await SeedVoucherAsync(f, 1000m, 0m, 0m,
            600m, 400m);

        var adjusted = await _db.Pos().EditReceiptAsync(actor, new ReceiptEditInput
        {
            VoucherId = voucherId, CustomerId = f.CustomerId,
            TreasuryId = f.TreasuryId, TreasuryMethodId = f.MethodId,
            Amount = 500, FeeAmount = 0
        });

        Assert.Equal(0m, await AllocatedAsync(voucherId));
        Assert.Equal(500m, await AllocatedAsync(adjusted.Id));
        Assert.Equal(300m, await ScalarAsync<decimal>("""
            SELECT amount FROM booking_payments WHERE voucher_id = @id
            """, new { id = adjusted.Id }));
        Assert.Equal(200m, await ScalarAsync<decimal>(
            "SELECT allocated_total FROM commercial_documents WHERE id = @id",
            new { id = f.InvoiceId }));
    }

    [Fact]
    public async Task Pos_receipt_edit_guard_rejects_cut_beyond_available()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("7");
        var (voucherId, _) = await SeedVoucherAsync(f, 1000m, 0m, 0m,
            1000m, 0m);
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "RAF-SP-7", NameAr = "مورد حارس POS" });
        await SqlAsync("""
            INSERT INTO operating_expenses (id, branch_id, doc_date, supplier_id,
                status, total_amount, treasury_id, treasury_method_id)
            VALUES (@id, @branch, current_date, @supplier, 'DRAFT', 900, @treasury,
                    @method)
            """, new { id = Guid.CreateVersion7(), branch = f.Branch,
                supplier = supplier.Id, treasury = f.TreasuryId, method = f.MethodId });

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Pos().EditReceiptAsync(actor, new ReceiptEditInput
            {
                VoucherId = voucherId, CustomerId = f.CustomerId,
                TreasuryId = f.TreasuryId, TreasuryMethodId = f.MethodId,
                Amount = 500, FeeAmount = 0
            }));
        Assert.Equal("validation.expense_treasury_balance", error.Code);
        Assert.Equal(1000m, await AllocatedAsync(voucherId));
        Assert.False(await ScalarAsync<bool>(
            "SELECT is_reversed FROM vouchers WHERE id = @id",
            new { id = voucherId }));
    }

    [Fact]
    public async Task Doctor_advance_edit_recalculates_allocation_and_due_pending()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var settings = _db.AccountingSettings();
        await settings.SetDefaultAsync(actor, PostingKeys.CustomerAdvances,
            chart["1110"].Id);
        await settings.SetDefaultAsync(actor, PostingKeys.CustomerReceivable,
            chart["1110"].Id);
        await settings.SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);
        var doctorAccountId = Guid.CreateVersion7();
        await _db.AccountRepo.CreateAsync(doctorAccountId, new AccountInput
        {
            Code = "115RAF8", NameAr = "دكتور إصلاح تخصيص",
            ParentId = chart["1100"].Id,
            AccountType = AccountTypes.AssetReceivable
        }, chart["1100"].Path + "115RAF8/", (short)(chart["1100"].Level + 1),
            actor.UserId);
        await settings.SetDefaultAsync(actor, PostingKeys.ExternalDoctor,
            doctorAccountId);
        var branch = await _db.CreateBranchAsync("RAF-B-8", "فرع دكتور إصلاح");
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "RAF-T-8", NameAr = "خزينة دكتور إصلاح",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        var methodId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateMethodAsync(methodId, new TreasuryMethodInput
        { TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي" }, actor.UserId);
        var category = await _db.PartnerRepo.CreateCategoryAsync(
            PartnerKind.Customer,
            new PartnerCategoryInput { Code = "RAF-CAT-8", NameAr = "تصنيف دكتور" });
        var doctor = await _db.Partners().CreateAsync(actor, PartnerKind.Customer,
            new PartnerInput
            {
                NameAr = "دكتور إصلاح تخصيص", CategoryId = category.Id,
                ScopeType = "BRANCH", BranchId = branch, Phone = "01000008",
                WhatsAppPhone = "01100008", IsExternalDoctor = true
            });
        var treasury = _db.TreasuryService();
        var shift = await treasury.OpenShiftAsync(actor, new ShiftInput
        {
            BranchId = branch, NormalShift = false, ExternalDoctorShift = true,
            ExternalDoctorCustomerId = doctor.Id
        });
        var warehouse = await _db.CreateWarehouseAsync("RAF-W-8", "مخزن دكتور",
            branch);
        var item = await _db.CreateItemAsync("RAF-IT-8", "خدمة دكتور");
        await SqlAsync(
            "UPDATE items SET item_type='SERVICE', execution_mode='direct' WHERE id=@id",
            new { id = item.Id });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = doctor.Id,
            Lines = { new BookingLineInput { ItemId = item.Id,
                UnitId = item.BaseUnitId, WarehouseId = warehouse,
                Quantity = 1, UnitPrice = 350 } }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);
        var bookingLine = (await _db.BookingService().GetAsync(actor, booking.Id))
            .Lines.Single();
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = bookingLine.Id, Quantity = 1 });
        // تنفيذ فعّال 122.50 من قيمة حجز 350: حصة غير مستحقة 227.50.
        var execution = await ScalarAsync<Guid>(
            "SELECT id FROM booking_executions WHERE booking_id = @id",
            new { id = booking.Id });
        var executionLine = await ScalarAsync<Guid>(
            "SELECT id FROM booking_execution_lines WHERE execution_id = @id",
            new { id = execution });
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "booking_execution",
            DocId = execution, LineId = executionLine, Field = "unit_price",
            NewValue = "122.50"
        });
        await _db.BookingCollections().CollectAdvanceAsync(actor,
            new AdvancePaymentInput
            {
                BranchId = branch, CustomerId = doctor.Id, TreasuryId = treasuryId,
                TreasuryMethodId = methodId, Amount = 122.50m
            });
        await treasury.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>(),
            new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor });
        Assert.Equal(122.50m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount),0) FROM booking_payments
            WHERE booking_id = @id
            """, new { id = booking.Id }));
        Assert.Equal(227.50m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount),0) FROM external_doctor_booking_closures
            WHERE booking_id = @id
            """, new { id = booking.Id }));

        // تعديل الدفعة المقدمة 122.50 ← 61.25 أثناء المراجعة: التخصيص
        // ينزل معها، والإغلاق يبقى 227.50، والمستحق يظهر 61.25.
        var advance = await ScalarAsync<Guid>("""
            SELECT id FROM vouchers WHERE branch_id = @branch
              AND receipt_type = 'ADVANCE'
            """, new { branch });
        var advanceLine = await ScalarAsync<Guid>(
            "SELECT id FROM voucher_lines WHERE voucher_id = @id",
            new { id = advance });
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = shift.Id, EntityType = "voucher", DocId = advance,
            LineId = advanceLine, Field = "amount", NewValue = "61.25"
        });
        Assert.Equal(61.25m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount),0) FROM booking_payments
            WHERE booking_id = @id
            """, new { id = booking.Id }));
        Assert.Equal(227.50m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(amount),0) FROM external_doctor_booking_closures
            WHERE booking_id = @id
            """, new { id = booking.Id }));
        var report = await treasury.GetShiftReportAsync(actor, shift.Id);
        Assert.Equal("review_edit", report.SnapshotSource);
        Assert.Contains(report.Lines, l => l.IsUnpaid && l.DueAmount == 61.25m);
    }
}
