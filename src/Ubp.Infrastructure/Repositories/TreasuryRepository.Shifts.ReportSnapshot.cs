using System.Text.Json;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تثبيت تقارير الشفتات (0345): لقطة كاملة للتقرير عند الإغلاق داخل
/// معاملته، ولقطة نهائية عند اعتماد المراجعة مع بقاء لقطة الإغلاق،
/// والمفتوح حي، وإعادة الفتح تجعل اللقطة جيلاً سابقاً بلا حذف وإعادة
/// الإغلاق جيل جديد وكل الأجيال محفوظة. القديم قبل التثبيت يثبت بشكله
/// الحالي عند أول فتح. الأسماء كما وقت الإغلاق، وتقنيع الإدارة العليا
/// عند العرض حسب صلاحية الناظر، وعلامات Audit خارج اللقطة تُلصق
/// بمفاتيح سطورها الثابتة، والطباعة من نفس مكوّن التقرير فتطبع اللقطة.
/// أدوات إصلاح الحالات القديمة تنشئ جيلاً موثقاً بسبب الإصلاح.
/// </summary>
public sealed partial class TreasuryRepository
{
    private const int ShiftReportSnapshotSchemaVersion = 1;
    private static readonly JsonSerializerOptions SnapshotJson = new();

    private sealed class ShiftReportSnapshotRow
    {
        public int Generation { get; set; }
        public string Source { get; set; } = "";
        public int SchemaVersion { get; set; }
        public string ReportJson { get; set; } = "";
        public DateTimeOffset CapturedAt { get; set; }
    }

    /// <summary>
    /// التقاط لقطة كاملة داخل معاملة الإغلاق/الاعتماد/الإصلاح نفسها:
    /// توليد حي بأسماء حقيقية، بلا علامات Audit، ثم جيل جديد حالي
    /// والجيل السابق يبقى محفوظاً غير حالي.
    /// </summary>
    private async Task CaptureShiftReportSnapshotAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftRow row, string source, string? reason,
        Guid userId, CancellationToken ct)
    {
        var shift = await MaterializeAsync(connection, row, ct, tx);
        var report = await GenerateShiftReportAsync(shift, connection, tx,
            canViewSenior: true, applyAuditMarks: false, ct);
        StripAuditMarks(report);
        report.SnapshotSource = source;

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_report_snapshots SET is_current = false
            WHERE shift_id = @shiftId AND is_current
            """, new { shiftId = row.Id }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO shift_report_snapshots
                (id, shift_id, generation, source, reason, schema_version,
                 report_json, is_current, captured_by)
            VALUES (@id, @shiftId,
                    COALESCE((SELECT MAX(generation) FROM shift_report_snapshots
                              WHERE shift_id = @shiftId), 0) + 1,
                    @source, @reason, @schemaVersion, @reportJson::jsonb, true, @userId)
            """, new
        {
            id = Guid.CreateVersion7(), shiftId = row.Id, source, reason,
            schemaVersion = ShiftReportSnapshotSchemaVersion,
            reportJson = JsonSerializer.Serialize(report, SnapshotJson), userId
        }, tx, cancellationToken: ct));
    }

    /// <summary>لقطة الشفت الحالية إن وجدت وبإصدار شكل معروف؛ غير ذلك حي.</summary>
    private static async Task<ShiftReport?> LoadShiftReportSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid shiftId,
        CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<ShiftReportSnapshotRow>(
            new CommandDefinition("""
                SELECT generation AS Generation, source AS Source,
                       schema_version AS SchemaVersion,
                       report_json::text AS ReportJson, captured_at AS CapturedAt
                FROM shift_report_snapshots
                WHERE shift_id = @shiftId AND is_current
                """, new { shiftId }, tx, cancellationToken: ct));
        if (row is null || row.SchemaVersion != ShiftReportSnapshotSchemaVersion)
            return null;
        ShiftReport? report;
        try
        {
            report = JsonSerializer.Deserialize<ShiftReport>(row.ReportJson, SnapshotJson);
        }
        catch (JsonException)
        {
            return null;
        }
        if (report is null) return null;
        report.SnapshotCapturedAt = row.CapturedAt;
        report.SnapshotSource = row.Source;
        report.SnapshotGeneration = row.Generation;
        return report;
    }

    /// <summary>
    /// شفت قديم مغلق قبل التثبيت بلا لقطة: يثبت بشكله الحالي عند أول فتح
    /// لتقريره مع توضيح تاريخ الحفظ، ذرياً وبلا تكرار عند فتح متزامن.
    /// </summary>
    public async Task EnsureLegacyShiftReportSnapshotAsync(Guid shiftId, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ShiftRow>(new CommandDefinition(
            ShiftSelect + " WHERE s.id = @shiftId FOR UPDATE OF s",
            new { shiftId }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (row.Status == ShiftStatuses.Closed &&
            await LoadShiftReportSnapshotAsync(connection, tx, shiftId, ct) is null)
            await CaptureShiftReportSnapshotAsync(connection, tx, row,
                "legacy_first_open", null, userId, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// بعد إصلاح حالة قديمة على شفت مغلق له لقطة: جيل جديد موثق بسبب
    /// الإصلاح بدل تعديل اللقطة بصمت — داخل معاملة الإصلاح نفسها.
    /// </summary>
    private async Task CaptureRepairReportSnapshotAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftRow row, string reason, Guid userId,
        CancellationToken ct)
    {
        if (row.Status != ShiftStatuses.Closed) return;
        var hasCurrent = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM shift_report_snapshots
                           WHERE shift_id = @shiftId AND is_current)
            """, new { shiftId = row.Id }, tx, cancellationToken: ct));
        if (hasCurrent)
            await CaptureShiftReportSnapshotAsync(connection, tx, row,
                "repair", reason, userId, ct);
    }

    /// <summary>
    /// تجديد حالة سداد الخدمات والمستحق ولقطة رصيد عملاء التقرير من
    /// المستندات الحية — لشفت مغلق مراجعته معلقة فقط، داخل معاملة
    /// التعديل/الاعتماد نفسها وقبل التقاط لقطة التقرير، حتى لا تعرض
    /// اللقطة الجديدة حالة سداد أو رصيد عميلة من لحظة الإغلاق بعد
    /// تعديل إيصالها. الشفت المفتوح حي أصلاً، والمعتمد نهائياً لا
    /// يُمسّ لا هو ولا لقطاته.
    /// </summary>
    private async Task RefreshPendingReviewServiceAndBalanceAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftRow row,
        Guid userId, CancellationToken ct)
    {
        if (row.Status != ShiftStatuses.Closed ||
            row.ReviewStatus != ShiftReviewStatuses.Pending) return;
        await RefreshShiftServiceAndBalanceSnapshotsAsync(connection, tx, row,
            userId, "review_edit", ct);
    }

    /// <summary>
    /// إعادة كتابة لقطتي حالة السداد ورصيد العملاء من الحساب الحي
    /// نفسه: سطور الخدمة الحالية تُحدَّث/تُضاف والسطور التي خرجت من
    /// خدمات الشفت تُحذف من اللقطة، ورصيد العملاء جيل جديد حالي
    /// والجيل السابق محفوظ غير حالي.
    /// </summary>
    private static async Task RefreshShiftServiceAndBalanceSnapshotsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftRow shift,
        Guid userId, string balanceSource, CancellationToken ct)
    {
        var rows = await LoadShiftServiceLinesAsync(connection, tx, shift.Id,
            shift.BranchId, shift.OpenedAt, shift.ClosedAt, ct);
        foreach (var row in rows)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO shift_service_status
                    (shift_id, booking_line_id, booking_id, customer_name, item_name,
                     employee_name, purchase_date, remaining_qty, unit_price,
                     remaining_value, due_amount, is_paid, frozen_by)
                VALUES (@shiftId, @bookingLineId, @bookingId, @customerName, @itemName,
                        @employeeName, @purchaseDate, @remainingQty, @unitPrice,
                        @remainingValue, @dueAmount, @isPaid, @userId)
                ON CONFLICT (shift_id, booking_line_id) DO UPDATE
                SET booking_id = EXCLUDED.booking_id,
                    customer_name = EXCLUDED.customer_name,
                    item_name = EXCLUDED.item_name,
                    employee_name = EXCLUDED.employee_name,
                    purchase_date = EXCLUDED.purchase_date,
                    remaining_qty = EXCLUDED.remaining_qty,
                    unit_price = EXCLUDED.unit_price,
                    remaining_value = EXCLUDED.remaining_value,
                    due_amount = EXCLUDED.due_amount, is_paid = EXCLUDED.is_paid,
                    frozen_by = EXCLUDED.frozen_by
                """, new
            {
                shiftId = shift.Id, bookingLineId = row.BookingLineId,
                bookingId = row.BookingId, customerName = row.CustomerName,
                itemName = row.ItemName, employeeName = row.EmployeeName,
                purchaseDate = row.PurchaseDate, remainingQty = row.RemainingQty,
                unitPrice = row.UnitPrice, remainingValue = row.RemainingValue,
                dueAmount = row.DueAmount, isPaid = row.IsPaid, userId
            }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM shift_service_status
            WHERE shift_id = @shiftId
              AND NOT (booking_line_id = ANY(@lineIds::uuid[]))
            """, new
        {
            shiftId = shift.Id,
            lineIds = rows.Select(r => r.BookingLineId).ToArray()
        }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_customer_balance_snapshots SET is_current = false
            WHERE shift_id = @shiftId AND is_current
            """, new { shiftId = shift.Id }, tx, cancellationToken: ct));
        await CaptureShiftBalanceSnapshotAsync(connection, tx, shift.Id,
            shift.BranchId, shift.OpenedAt,
            shift.ClosedAt ?? DateTimeOffset.UtcNow, shift.ClosedAt, userId,
            balanceSource, ct);
    }

    /// <summary>
    /// بعد تعديل أو حذف ناجح من «تعديل بيانات الشفت» لشفت مغلق مراجعته
    /// معلقة: جيل جديد موثق من اللقطة داخل معاملة التعديل نفسها، حتى
    /// يطابق التقرير المعروض المستندات الحية التي سيراجعها المحاسب،
    /// مع بقاء جيل الإغلاق محفوظاً غير حالي. الشفت المفتوح حي بلا لقطة،
    /// والمعتمد لا تُجدَّد لقطته هنا (تعديل الخدمة المنفذة بعده يُقيَّد
    /// على الشفت المفتوح الحالي، لا على تقرير الشفت المعتمد).
    /// </summary>
    internal async Task CaptureReviewEditReportSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid shiftId,
        string reason, Guid userId, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<ShiftRow>(
            new CommandDefinition(ShiftSelect + " WHERE s.id = @shiftId FOR UPDATE OF s",
                new { shiftId }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (row.Status != ShiftStatuses.Closed ||
            row.ReviewStatus != ShiftReviewStatuses.Pending) return;
        // حالة السداد والمستحق ورصيد العميلة تتجدد قبل لقطة التقرير،
        // وإلا حملت اللقطة الجديدة أرقام لحظة الإغلاق.
        await RefreshPendingReviewServiceAndBalanceAsync(connection, tx, row,
            userId, ct);
        var hasCurrent = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM shift_report_snapshots
                           WHERE shift_id = @shiftId AND is_current)
            """, new { shiftId }, tx, cancellationToken: ct));
        if (hasCurrent)
            await CaptureShiftReportSnapshotAsync(connection, tx, row,
                "review_edit", reason, userId, ct);
    }

    /// <summary>علامات Audit طبقة مراجعة فوق التقرير لا جزء من لقطته.</summary>
    private static void StripAuditMarks(ShiftReport report)
    {
        report.CanAudit = false;
        report.CanSettleMeterDifference = false;
        report.SnapshotCapturedAt = null;
        report.SnapshotGeneration = null;
        foreach (var line in report.Lines)
        {
            line.AuditMarked = false;
            line.AuditMarkedByName = null;
            line.AuditMarkedAt = null;
        }
        foreach (var expense in report.Expenses)
        {
            expense.AuditMarked = false;
            expense.AuditMarkedByName = null;
            expense.AuditMarkedAt = null;
        }
        foreach (var count in report.CashCounts)
        {
            count.AuditMarked = false;
            count.AuditMarkedByName = null;
            count.AuditMarkedAt = null;
        }
        foreach (var meter in report.Meters)
        {
            meter.AuditMarked = false;
            meter.AuditMarkedByName = null;
            meter.AuditMarkedAt = null;
        }
        foreach (var appointment in report.TomorrowAppointments)
        {
            appointment.AuditMarked = false;
            appointment.AuditMarkedByName = null;
            appointment.AuditMarkedAt = null;
        }
        report.TomorrowBookingsConfirmedAuditMarked = false;
        report.TomorrowBookingsConfirmedAuditMarkedByName = null;
        report.TomorrowBookingsConfirmedAuditMarkedAt = null;
        report.TomorrowBookingsUnconfirmedAuditMarked = false;
        report.TomorrowBookingsUnconfirmedAuditMarkedByName = null;
        report.TomorrowBookingsUnconfirmedAuditMarkedAt = null;
        report.IdleCustomersAuditMarked = false;
        report.IdleCustomersAuditMarkedByName = null;
        report.IdleCustomersAuditMarkedAt = null;
    }

    /// <summary>
    /// تقنيع أسماء موظفي الإدارة العليا عند عرض اللقطة حسب صلاحية
    /// الناظر (0326): اللقطة تحفظ الأسماء الحقيقية كما وقت الإغلاق،
    /// ومن لا صلاحية له لا يصله الاسم في أي حقل أو نص ملاحظات.
    /// </summary>
    private async Task MaskSeniorNamesInSnapshotAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, ShiftReport report, CancellationToken ct)
    {
        if (CanViewSenior) return;
        var names = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT name_ar FROM employees
            WHERE is_senior_management AND name_ar <> ''
            """, transaction: tx, cancellationToken: ct))).ToList();
        if (names.Count == 0) return;
        string? Mask(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (var name in names)
                text = text.Replace(name, "موظف إدارة عليا", StringComparison.Ordinal);
            return text;
        }
        foreach (var line in report.Lines)
        {
            line.EmployeeName = Mask(line.EmployeeName);
            line.ComplaintEmployeeName = Mask(line.ComplaintEmployeeName);
        }
        foreach (var expense in report.Expenses)
            expense.Description = Mask(expense.Description);
        foreach (var unpaid in report.UnpaidServices)
            unpaid.EmployeeName = Mask(unpaid.EmployeeName);
        foreach (var appointment in report.TomorrowAppointments)
            appointment.EmployeeName = Mask(appointment.EmployeeName);
    }
}
