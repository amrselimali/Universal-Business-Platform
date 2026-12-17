using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>ترحيل قيود المرتبات — جزء عكس الترحيل (الصنف partial).</summary>
public sealed partial class PayrollPostingService
{
    /// <summary>
    /// عكس ترحيل الدورة عند إعادة الفتح (البند 2) — يُستدعى من ReopenAsync قبل تغيير
    /// الحالة، ويغيّر الحالة إلى Calculated في نفس المعاملة: (أ) عكس كل قيود الاستحقاق
    /// المرحّلة وتعليم روابطها 'reversed'؛ (ب) عكس قيود تسويات «ضمن المرتب» واستهلاك
    /// المحرك (origin='engine') وإعادة journal_entry_id إلى NULL ليعيد الترحيل إنشاءها؛
    /// (ج) قيد سبق عكسه يدوياً من شاشة القيود يُتخطَّى عكسه ويُعلَّم رابطه دون فشل؛
    /// (د) قيد مسودة لم يُرحَّل أصلاً يُلغى (cancelled) داخل المعاملة بدل تركه يتيماً
    /// بلا رابط (طفيفة 3) — فيتحرر source_id من الفهرس الفريد أيضاً.
    /// فحص الفترة المغلقة لتاريخ العكس يتم داخل المعاملة نفسها على اتصالها قبل أي
    /// عكس (طفيفة 4)، فيرى إغلاقاً أُقرّ بعد السرد وقبل العكس؛ والتريجر احتياطي
    /// عند الترحيل. تاريخ قيد العكس: اليوم (القرار 2). يُرجع عدد القيود المعكوسة فعلاً.
    /// </summary>
    public async Task<int> ReopenPostingAsync(Guid runId, int expectedVersion, Guid userId,
        CancellationToken ct = default)
    {
        var reversalDate = DateTime.Today;
        await using var connection = await _factory.OpenAsync(ct);

        // السرد قبل فتح المعاملة (قراءة فقط، بلا كتابة): روابط الاستحقاق وقيود
        // تسويات «ضمن المرتب» المرتبطة بالدورة، وفروعها لفحص الفترة.
        var links = await _runs.ListJournalLinksAsync(connection, null, runId, ct);
        var settlements = await _settlements.ListPostedPayrollSettlementEntriesAsync(
            connection, null, runId, ct);
        var branches = links.Select(l => l.BranchId)
            .Concat(settlements.Select(s => s.BranchId)).Distinct().ToList();

        var reversed = 0;
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // فحص الفترة المغلقة داخل المعاملة (طفيفة 4): على اتصال المعاملة نفسه
            // قبل أي عكس — قيد العكس يُرحَّل فوراً بتاريخ اليوم، ففترة اليوم
            // المغلقة تُرفض برسالة تحقق مسماة قبل أي كتابة.
            foreach (var branchId in branches)
                await AssertPeriodOpenInTxAsync(connection, tx,
                    DateOnly.FromDateTime(reversalDate), branchId, ct);

            foreach (var link in links)
            {
                // قيد غير مرحّل أو معكوس من قبل (يدوياً من شاشة القيود): يُتخطَّى عكسه
                // ويُعلَّم رابطه معكوساً — إعادة الفتح لا تفشل (سيناريو 5).
                if (link.EntryStatus == EntryStatuses.Posted && !link.IsReversed)
                {
                    await _posting.ReverseAsync(connection, tx, link.JournalEntryId, userId,
                        reversalDate, ct);
                    reversed++;
                }
                else if (link.EntryStatus == EntryStatuses.Draft)
                {
                    // قيد مسودة لم يُرحَّل: يُلغى داخل المعاملة بدل تركه يتيماً بلا
                    // رابط بعد تعليم الرابط معكوساً (طفيفة 3).
                    await CancelDraftEntryInTxAsync(connection, tx, link.JournalEntryId,
                        userId, ct);
                }
                await _runs.MarkJournalLinkReversedAsync(connection, tx, link.LinkId, ct);
            }

            foreach (var settlement in settlements)
            {
                if (settlement.EntryStatus == EntryStatuses.Posted && !settlement.IsReversed)
                {
                    await _posting.ReverseAsync(connection, tx, settlement.JournalEntryId,
                        userId, reversalDate, ct);
                    reversed++;
                }
                else if (settlement.EntryStatus == EntryStatuses.Draft)
                {
                    // قيد تسوية مسودة لم يُرحَّل: يُلغى داخل المعاملة قبل فكّ
                    // رابطه (طفيفة 3) — وإلا بقي يتيماً للأبد.
                    await CancelDraftEntryInTxAsync(connection, tx, settlement.JournalEntryId,
                        userId, ct);
                }
                // تحديث لا حذف: الصف نفسه يبقى ويُحدَّث بـ upsert عند إعادة الحساب.
                await _settlements.ClearSettlementJournalAsync(connection, tx,
                    settlement.SettlementId, ct);
            }

            // سلف الصافي السالب (0313): تُعكس قيودها وتُلغى صفوفها مع عكس الترحيل —
            // غير المحصَّل فقط، فدين حُصِّل منه شيء يبقى قائماً.
            reversed += await ReverseNegativeNetAdvancesAsync(connection, tx, runId, userId,
                reversalDate, ct);

            if (!await _runs.UpdateStatusAsync(connection, tx, runId, expectedVersion,
                    PayrollRunStatuses.Calculated, ct))
                throw new ConflictException("payroll.run.version_conflict");
            await tx.CommitAsync(ct);
            return reversed;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// فحص الفترة المغلقة على اتصال/معاملة خارجية — مرآة
    /// <c>PayrollRunRepository.AssertPeriodOpenAsync</c> (نفس الدالة ونفس ترجمة
    /// الخطأ) لكن على اتصال المعاملة نفسها، فيكون الفحص داخل المعاملة لا قبلها.
    /// </summary>
    private static async Task AssertPeriodOpenInTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, DateOnly date, Guid branchId, CancellationToken ct)
    {
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_assert_period_open(@date::date, @branchId, 'ACCOUNTING')",
                new { date, branchId }, tx, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.MessageText.StartsWith("PERIOD_CLOSED",
            StringComparison.Ordinal))
        {
            var period = ex.MessageText.Split(':', 2).ElementAtOrDefault(1)?.Trim() ?? "";
            throw new ValidationAppException("validation.payroll_period_closed",
                new Dictionary<string, string> { ["period"] = period });
        }
    }

    /// <summary>
    /// إلغاء قيد مسودة داخل المعاملة نفسها — مرآة
    /// <c>JournalEntryRepository.CancelAsync</c> (نفس الشرط: مسودة فقط) بلا
    /// اتصال مستقل، فيتحد الإلغاء مع عكس الدورة ذرياً.
    /// </summary>
    private static async Task CancelDraftEntryInTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid entryId, Guid userId, CancellationToken ct) =>
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE journal_entries SET status = 'cancelled', updated_by = @userId
            WHERE id = @entryId AND status = 'draft'
            """, new { entryId, userId }, tx, cancellationToken: ct));

    /// <summary>نوع رابط قيد الاستحقاق المجمّع للدورة (0309) — صف واحد لكل دورة.</summary>
    internal const string AccrualPostingType = "accrual";

    /// <summary>
    /// تاريخ الاستحقاق الافتراضي (0309): آخر يوم في شهر <paramref name="salaryTo"/> —
    /// الشهر الذي تنتهي فيه فترة المرتب — بدل SalaryTo نفسها.
    /// </summary>
    internal static DateOnly DefaultAccrualDate(DateOnly salaryTo) =>
        new(salaryTo.Year, salaryTo.Month, DateTime.DaysInMonth(salaryTo.Year, salaryTo.Month));

    /// <summary>معرّف مصدر قيد الاستحقاق المجمّع لفرع: حتمي من (الدورة، الفرع) بـMD5،
    /// والفهرس الفريد (source_type, source_id) يمنع تكرار قيد الفرع في نفس الدورة.</summary>
    private static Guid AccrualSourceId(Guid runId, Guid branchId)
    {
        var bytes = new byte[32];
        runId.ToByteArray().CopyTo(bytes, 0);
        branchId.ToByteArray().CopyTo(bytes, 16);
        return new Guid(MD5.HashData(bytes));
    }

    /// <summary>معرّف مصدر إعادة ترحيل قيد فرع بعد العكس: MD5 من (الدورة، الفرع، القيد
    /// المعكوس السابق) — حتمي ومميز لكل إعادة ترحيل ولكل فرع.</summary>
    private static Guid AccrualSourceId(Guid runId, Guid branchId, Guid previousEntryId)
    {
        var bytes = new byte[48];
        runId.ToByteArray().CopyTo(bytes, 0);
        branchId.ToByteArray().CopyTo(bytes, 16);
        previousEntryId.ToByteArray().CopyTo(bytes, 32);
        return new Guid(MD5.HashData(bytes));
    }

    /// <summary>معرّف مصدر قيد الدورة: حتمي وفريد لكل (دورة، موظف) — MD5 من بايتات
    /// معرّفي الدورة والموظف. الفهرس الفريد (source_type, source_id) يمنع ترحيل
    /// دورتين لنفس الموظف بنفس source_id، فلا يصح تمرير EmployeeId وحده هنا.</summary>
    private static Guid PostingSourceId(Guid runId, Guid employeeId)
    {
        var bytes = new byte[32];
        runId.ToByteArray().CopyTo(bytes, 0);
        employeeId.ToByteArray().CopyTo(bytes, 16);
        return new Guid(MD5.HashData(bytes));
    }

    /// <summary>معرّف مصدر قيد إعادة الترحيل بعد العكس: MD5 من بايتات معرّفي الدورة
    /// والموظف ومعرّف القيد المعكوس السابق — حتمي ومميز لكل دورة إعادة ترحيل،
    /// فيتعاقب الاشتقاق مع كل إعادة فتح (الرابط يُحدَّث بالقيد الجديد عند كل ترحيل).</summary>
    private static Guid PostingSourceId(Guid runId, Guid employeeId, Guid previousEntryId)
    {
        var bytes = new byte[48];
        runId.ToByteArray().CopyTo(bytes, 0);
        employeeId.ToByteArray().CopyTo(bytes, 16);
        previousEntryId.ToByteArray().CopyTo(bytes, 32);
        return new Guid(MD5.HashData(bytes));
    }
}
