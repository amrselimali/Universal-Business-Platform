using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إضافة عملية فائتة داخل شفت مغلق تحت المراجعة (0380): مصروف وسند
/// صرف وسداد مؤجل مربوطة بالشفت بتاريخ يومه وسبب إلزامي، تظهر في
/// تقريره وترحّل مع اعتماد المراجعة، والشفت المعتمد يرفضها.
/// </summary>
public sealed class MissedShiftOperationTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public MissedShiftOperationTests(TestDb db) => _db = db;

    [Fact]
    public async Task Missed_expense_voucher_and_deferred_post_with_review()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MO-B-1", "فرع عملية فائتة");
        var supplier = await _db.PartnerRepo.CreateAsync(PartnerKind.Supplier,
            new PartnerInput { Code = "MO-S-1", NameAr = "مورد فائتة" });
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "MO-T-1", chart["1101"].Id);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 1000);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.OperatingExpense, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierPayable, chart["2100"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.SupplierAdvances, chart["2100"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashOverShort, chart["5300"].Id);

        // مصروف آجل مرحّل قبل الشفت لسداده فائتاً.
        var deferredDraft = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, DocDate = DateTime.Today,
                SupplierId = supplier.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        Description = "آجل فائت", Quantity = 1, UnitPrice = 300
                    }
                }
            });
        var deferred = await _db.OperatingExpenses().PostAsync(actor, deferredDraft.Id);

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await shifts.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
            {
                new() { TreasuryId = treasuryId, CountedCash = 0 }
            });

        // بلا سبب مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, TreasuryId = treasuryId,
                MissedShiftId = shift.Id,
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Quantity = 1, UnitPrice = 100
                    }
                }
            }));

        var expense = await _db.OperatingExpenses().CreateAsync(actor,
            new OperatingExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, TreasuryId = treasuryId,
                MissedShiftId = shift.Id, MissedReason = "فات تسجيله",
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Description = "مصروف فائت",
                        Quantity = 1, UnitPrice = 100
                    }
                }
            });
        Assert.Equal(shift.Id, expense.ShiftId);
        Assert.True(expense.IsDraft);

        var methods = await shifts.ListMethodsAsync(actor, treasuryId);
        var voucher = await shifts.CreateVoucherAsync(actor, new VoucherInput
        {
            VoucherType = VoucherTypes.Payment, BranchId = branch,
            PartyId = supplier.Id, PartyName = supplier.NameAr,
            TreasuryId = treasuryId, MissedShiftId = shift.Id,
            MissedReason = "فات تسجيله",
            Lines =
            {
                new VoucherLineInput
                {
                    TreasuryMethodId = methods[0].Id, Amount = 50
                }
            }
        });
        Assert.Equal(shift.Id, voucher.ShiftId);
        Assert.True(voucher.IsDraft);

        var payment = await _db.OperatingExpenses().PayDeferredAsync(actor,
            new OperatingExpensePaymentInput
            {
                ExpenseId = deferred.Id, TreasuryId = treasuryId, Amount = 300,
                MissedShiftId = shift.Id, MissedReason = "فات تسجيله"
            });
        Assert.Equal(shift.Id, payment.ShiftId);

        // التقرير بعد الإضافة: المصروف والسداد ظاهران والمتوقع ناقص الكل.
        var report = await shifts.GetShiftReportAsync(actor, shift.Id);
        Assert.Contains(report.Expenses, e => e.Amount == 100);
        Assert.Contains(report.Expenses, e => e.Amount == 300);
        var count = Assert.Single(report.CashCounts,
            c => c.TreasuryId == treasuryId);
        Assert.Equal(-450m, count.ExpectedCash);
        Assert.Equal(450m, count.Variance);

        await shifts.ReviewShiftAsync(actor, shift.Id);

        var postedExpense = await _db.OperatingExpenses().GetAsync(actor, expense.Id);
        Assert.False(postedExpense.IsDraft);
        var postedVoucher = await shifts.GetVoucherAsync(actor, voucher.Id);
        Assert.False(postedVoucher.IsDraft);
        await using var connection = await _db.Factory.OpenAsync();
        var draftEntries = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM journal_entries
            WHERE shift_id = @shiftId AND status = 'draft'
            """, new { shiftId = shift.Id });
        Assert.Equal(0, draftEntries);

        // بعد الاعتماد الإضافة مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.OperatingExpenses().CreateAsync(actor, new OperatingExpenseInput
            {
                BranchId = branch, SupplierId = supplier.Id, TreasuryId = treasuryId,
                MissedShiftId = shift.Id, MissedReason = "متأخر",
                Lines =
                {
                    new OperatingExpenseLineInput
                    {
                        AccountId = chart["5300"].Id, Quantity = 1, UnitPrice = 10
                    }
                }
            }));
    }

    /// <summary>
    /// حجز خدمة فائت محصَّل وتنفيذ جلسة فائت داخل شفت تحت المراجعة
    /// (0381): يظهران في تقريره ومتوقعه، وقيودهما مسودة مربوطة به
    /// ترحّل مع اعتماد المراجعة، وبعد الاعتماد الإضافة مرفوضة.
    /// </summary>
    [Fact]
    public async Task Missed_booking_and_execution_post_with_review()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MO-B-2", "فرع حجز فائت");
        var warehouse = await _db.CreateWarehouseAsync("MO-W-2", "مخزن حجز فائت", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "MO-U-2", NameAr = "وحدة حجز فائت" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "MO-SV-2", NameAr = "خدمة حجز فائت", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "MO-C-2", NameAr = "عميلة حجز فائت" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "MO-E-2", NameAr = "منفذ حجز فائت", IsServiceExecutor = true },
            actor.UserId);
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "MO-T-2", chart["1101"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashOverShort, chart["5300"].Id);

        // حجز قائم بكمية متبقية لتنفيذ جلسة فائتة عليه.
        var existing = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId,
                    WarehouseId = warehouse, Quantity = 2, UnitPrice = 150
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(existing.Id, actor.UserId, reserveStock: false);
        var existingLine = (await _db.BookingService().GetAsync(actor, existing.Id))
            .Lines.Single();

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await shifts.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
            {
                new() { TreasuryId = treasuryId, CountedCash = 0 }
            });

        // بلا سبب مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
            {
                BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
                MissedShiftId = shift.Id,
                Lines =
                {
                    new PosLineInput
                    {
                        ItemId = service.Id, UnitId = service.BaseUnitId,
                        Quantity = 1, UnitPrice = 200
                    }
                }
            }));

        var methods = await shifts.ListMethodsAsync(actor, treasuryId);
        var receipt = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
            MissedShiftId = shift.Id, MissedReason = "فات تسجيله",
            Lines =
            {
                new PosLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId,
                    Quantity = 1, UnitPrice = 200
                }
            },
            Payments =
            {
                new PosPaymentInput
                {
                    TreasuryId = treasuryId, TreasuryMethodId = methods[0].Id,
                    Amount = 200
                }
            }
        });
        Assert.Equal(200m, receipt.Paid);

        var execution = await _db.Executions().ExecuteAsync(actor,
            new BookingExecutionInput
            {
                BookingLineId = existingLine.Id, Quantity = 1,
                EmployeeId = employeeId,
                MissedShiftId = shift.Id, MissedReason = "فات تسجيلها"
            });

        // التقرير: التحصيل والإيراد ظاهران والمتوقع زائد المحصل.
        var report = await shifts.GetShiftReportAsync(actor, shift.Id);
        Assert.Contains(report.Lines, l => l.Collected == 200m);
        Assert.Contains(report.Lines, l => l.Revenue == 150m);
        var count = Assert.Single(report.CashCounts,
            c => c.TreasuryId == treasuryId);
        Assert.Equal(200m, count.ExpectedCash);
        Assert.Equal(-200m, count.Variance);

        await using var connection = await _db.Factory.OpenAsync();
        var draftEntries = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM journal_entries
            WHERE shift_id = @shiftId AND status = 'draft'
            """, new { shiftId = shift.Id });
        // قيد تحصيل الحجز مسودة مربوطة بالشفت؛ قيد إيراد التنفيذ ينشأ
        // عند ترحيل دورة التنفيذ مع اعتماد المراجعة.
        Assert.True(draftEntries >= 1);
        Assert.Equal(shift.Id, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT shift_id FROM bookings WHERE id = @id",
            new { id = receipt.BookingId }));
        Assert.Equal(shift.Id, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT shift_id FROM booking_executions WHERE id = @id",
            new { id = execution.ExecutionId }));

        await shifts.ReviewShiftAsync(actor, shift.Id);

        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM journal_entries
            WHERE shift_id = @shiftId AND status = 'draft'
            """, new { shiftId = shift.Id }));
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM booking_executions WHERE id = @id",
            new { id = execution.ExecutionId }));

        // بعد الاعتماد الإضافة مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            {
                BookingLineId = existingLine.Id, Quantity = 1,
                EmployeeId = employeeId,
                MissedShiftId = shift.Id, MissedReason = "متأخرة"
            }));
    }

    /// <summary>
    /// تسليم نقدية فائت داخل شفت تحت المراجعة (0382): مربوط بالشفت
    /// بتاريخ يومه وسبب إلزامي، يظهر في تقريره ومتوقعه بالمبلغ
    /// والعمولة، وقيده مسودة ترحّل مع اعتماد المراجعة، وبعد الاعتماد
    /// الإضافة مرفوضة، ولا يحجز المتاح الحالي ثانية.
    /// </summary>
    [Fact]
    public async Task Missed_cash_handover_posts_with_review()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CashClearing,
            chart["1101"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashHandoverCommission, chart["5300"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashOverShort, chart["5300"].Id);
        var branch = await _db.CreateBranchAsync("MO-B-3", "فرع تسليم فائت");
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "MO-T-3", NameAr = "خزينة تسليم فائت",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, actor.UserId);

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await shifts.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
            {
                new() { TreasuryId = treasuryId, CountedCash = 0 }
            });

        // بلا سبب مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            shifts.CreateCashHandoverAsync(actor, new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 500,
                MissedShiftId = shift.Id
            }));

        // بلا رصيد حالي: الحارس مستثنى لأن النقد خرج واتعدّ.
        var handoverId = await shifts.CreateCashHandoverAsync(actor,
            new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 500,
                CommissionAmount = 25, MissedShiftId = shift.Id,
                MissedReason = "فات تسجيله"
            });

        var report = await shifts.GetShiftReportAsync(actor, shift.Id);
        Assert.Contains(report.Expenses, e => e.Amount == 500 && e.Status == "DRAFT");
        Assert.Contains(report.Expenses, e => e.Amount == 25 && e.Status == "DRAFT");
        var count = Assert.Single(report.CashCounts, c => c.TreasuryId == treasuryId);
        Assert.Equal(-525m, count.ExpectedCash);
        Assert.Equal(525m, count.Variance);

        await using var connection = await _db.Factory.OpenAsync();
        Assert.Equal(shift.Id, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT shift_id FROM cash_handovers WHERE id = @id", new { id = handoverId }));
        Assert.Equal("draft", await connection.ExecuteScalarAsync<string>("""
            SELECT e.status FROM journal_entries e
            JOIN cash_handovers h ON h.journal_entry_id = e.id WHERE h.id = @id
            """, new { id = handoverId }));

        await shifts.ReviewShiftAsync(actor, shift.Id);
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>("""
            SELECT e.status FROM journal_entries e
            JOIN cash_handovers h ON h.journal_entry_id = e.id WHERE h.id = @id
            """, new { id = handoverId }));

        // بعد الاعتماد الإضافة مرفوضة.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            shifts.CreateCashHandoverAsync(actor, new CashHandoverInput
            {
                BranchId = branch, TreasuryId = treasuryId, Amount = 10,
                MissedShiftId = shift.Id, MissedReason = "متأخر"
            }));
    }

    /// <summary>
    /// استكمال حقول الحجز والتنفيذ الفائتين: خصم وملاحظات وصلاحية
    /// ومسؤول ودفعة غير مخصصة زيادةً واستخدامًا في الحجز، وتحصيل مع
    /// التنفيذ في نفس العملية مربوط بالشفت يرحّل مع اعتماد مراجعته،
    /// وتحصيل فوق المستحق يرفض العملية كلها بلا تنفيذ.
    /// </summary>
    [Fact]
    public async Task Missed_booking_fields_and_execution_collection()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MO-B-4", "فرع حقول فائتة");
        var warehouse = await _db.CreateWarehouseAsync("MO-W-4", "مخزن حقول فائتة", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "MO-U-4", NameAr = "وحدة حقول فائتة" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "MO-SV-4", NameAr = "خدمة حقول فائتة", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "MO-C-4", NameAr = "عميلة حقول فائتة" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "MO-E-4", NameAr = "مسؤول حقول فائتة", IsServiceExecutor = true },
            actor.UserId);
        var treasuryId = await _db.CreateTreasuryAsync(actor.UserId, branch,
            "MO-T-4", chart["1101"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor,
            PostingKeys.CashOverShort, chart["5300"].Id);

        var existing = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId,
                    WarehouseId = warehouse, Quantity = 2, UnitPrice = 150
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(existing.Id, actor.UserId, reserveStock: false);
        var existingLine = (await _db.BookingService().GetAsync(actor, existing.Id))
            .Lines.Single();

        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await shifts.CloseShiftAsync(actor, shift.Id,
            new List<ShiftCashCountInput>
            {
                new() { TreasuryId = treasuryId, CountedCash = 0 }
            });
        var methods = await shifts.ListMethodsAsync(actor, treasuryId);

        // حجز فائت بخصم 10% على 200 = 180، محصل 250 والزيادة 70
        // دفعة غير مخصصة مؤكدة، بملاحظات وصلاحية ومسؤول.
        var expiry = DateTime.Today.AddMonths(3);
        var receipt = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
            Notes = "ملاحظة حجز فائت",
            ExpiresAt = new DateTimeOffset(expiry, TimeSpan.Zero),
            UnallocatedAdvanceAmount = 70,
            MissedShiftId = shift.Id, MissedReason = "فات تسجيله",
            Lines =
            {
                new PosLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId,
                    Quantity = 1, UnitPrice = 200, DiscountPercent = 10,
                    OperationType = ServiceOperationTypes.Normal,
                    EmployeeId = employeeId
                }
            },
            Payments =
            {
                new PosPaymentInput
                {
                    TreasuryId = treasuryId, TreasuryMethodId = methods[0].Id,
                    Amount = 250
                }
            }
        });
        Assert.Equal(180m, receipt.Total);
        Assert.Equal(70m, receipt.UnallocatedAdvanceAmount);

        // حجز ثانٍ يستخدم الدفعة غير المخصصة 70 ويحصل 30 من 100.
        var second = await _db.Pos().CheckoutAsync(actor, new PosCheckoutInput
        {
            BranchId = branch, CustomerId = customer.Id, WarehouseId = warehouse,
            UnallocatedAdvanceUseAmount = 70,
            MissedShiftId = shift.Id, MissedReason = "فات تسجيله",
            Lines =
            {
                new PosLineInput
                {
                    ItemId = service.Id, UnitId = service.BaseUnitId,
                    Quantity = 1, UnitPrice = 100
                }
            },
            Payments =
            {
                new PosPaymentInput
                {
                    TreasuryId = treasuryId, TreasuryMethodId = methods[0].Id,
                    Amount = 30
                }
            }
        });
        Assert.Equal(70m, second.UnallocatedAdvanceUseAmount);

        await using var connection = await _db.Factory.OpenAsync();
        Assert.Equal("ملاحظة حجز فائت", await connection.ExecuteScalarAsync<string>(
            "SELECT notes FROM bookings WHERE id = @id", new { id = receipt.BookingId }));
        Assert.Equal(10m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT discount_percent FROM booking_lines WHERE booking_id = @id",
            new { id = receipt.BookingId }));
        Assert.Equal(employeeId, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT employee_id FROM booking_lines WHERE booking_id = @id",
            new { id = receipt.BookingId }));

        // تحصيل فوق المستحق (300) يرفض التنفيذ والتحصيل معًا.
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
            {
                BookingLineId = existingLine.Id, Quantity = 1,
                EmployeeId = employeeId, CollectionAmount = 400,
                CollectionTreasuryId = treasuryId,
                CollectionMethodId = methods[0].Id,
                MissedShiftId = shift.Id, MissedReason = "فاتت"
            }));
        Assert.Equal(0m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT delivered_qty FROM booking_lines WHERE id = @id",
            new { id = existingLine.Id }));

        // تنفيذ فائت مع تحصيل 120 في نفس العملية.
        var execution = await _db.Executions().ExecuteAsync(actor,
            new BookingExecutionInput
            {
                BookingLineId = existingLine.Id, Quantity = 1,
                EmployeeId = employeeId, CollectionAmount = 120,
                CollectionTreasuryId = treasuryId,
                CollectionMethodId = methods[0].Id,
                MissedShiftId = shift.Id, MissedReason = "فاتت"
            });
        Assert.NotNull(execution.CollectionVoucherId);
        Assert.Equal(shift.Id, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT shift_id FROM vouchers WHERE id = @id",
            new { id = execution.CollectionVoucherId }));
        Assert.Equal(120m, await connection.ExecuteScalarAsync<decimal>(
            "SELECT amount FROM booking_payments WHERE voucher_id = @id",
            new { id = execution.CollectionVoucherId }));
        Assert.Equal("draft", await connection.ExecuteScalarAsync<string>("""
            SELECT e.status FROM journal_entries e
            JOIN vouchers v ON v.journal_entry_id = e.id WHERE v.id = @id
            """, new { id = execution.CollectionVoucherId }));

        // التقرير: محصل الحجزين والتنفيذ في متوقع الخزينة.
        var report = await shifts.GetShiftReportAsync(actor, shift.Id);
        var count = Assert.Single(report.CashCounts, c => c.TreasuryId == treasuryId);
        Assert.Equal(400m, count.ExpectedCash);

        await shifts.ReviewShiftAsync(actor, shift.Id);
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>("""
            SELECT e.status FROM journal_entries e
            JOIN vouchers v ON v.journal_entry_id = e.id WHERE v.id = @id
            """, new { id = execution.CollectionVoucherId }));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM journal_entries
            WHERE shift_id = @shiftId AND status = 'draft'
            """, new { shiftId = shift.Id }));
    }
}
