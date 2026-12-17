using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// ترحيل قيود سلف «الصافي السالب» (0313): قيد واحد لكل سلفة — مدين حساب سلف
/// الموظفين / دائن المستحقات — فيمسح المدين الذي تركه الصافي السالب في قيد
/// الاستحقاق، ويبقى الدين على الموظف يُخصم في الدورة القادمة عبر LOAN_DEDUCTION.
/// القيد يُنشأ ويُرحَّل داخل معاملة ترحيل الدورة نفسها فلا يُرحَّل نصف عمل.
/// </summary>
public sealed partial class PayrollPostingService
{
    /// <summary>ترحيل سلف الصافي السالب المسودة لهذه الدورة — يُرجع عدد القيود المنشأة.</summary>
    private async Task<int> PostNegativeNetAdvancesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, PayrollRun run, Guid journalId,
        IReadOnlyDictionary<string, Guid> defaults, DateOnly entryDate, Guid userId,
        CancellationToken ct)
    {
        var advances = await _runs.ListNegativeNetAdvancesAsync(connection, tx, run.Id, ct);
        var drafts = advances.Where(x => x.Status == "draft").ToList();
        if (drafts.Count == 0) return 0;

        // الحساب مطلوب صراحةً: بلا «حساب سلف الموظفين» لا يُرحَّل القيد على حساب
        // آخر بالاحتياطي الصامت (نفس قاعدة بقية حسابات الترحيل).
        var advancesAccount = NeedAccount(defaults, PostingKeys.EmployeeAdvances);
        var payableAccount = NeedAccount(defaults, PostingKeys.PayrollPayable);

        var posted = 0;
        foreach (var advance in drafts)
        {
            var entryId = Guid.NewGuid();
            await _entries.CreateDraftAsync(connection, tx, entryId, new JournalEntryInput
            {
                JournalId = journalId,
                BranchId = advance.BranchId,
                EntryDate = entryDate.ToDateTime(TimeOnly.MinValue),
                Reference = $"PAYROLL-{run.Id:N}",
                Description = $"Negative net pay advance {advance.EmployeeCode} — " +
                    $"{run.SalaryFrom:yyyy-MM-dd} - {run.SalaryTo:yyyy-MM-dd}",
                Lines = new List<JournalEntryLineInput>
                {
                    new()
                    {
                        AccountId = advancesAccount, Debit = advance.Amount, Credit = 0,
                        Description = "Negative net pay transferred to employee advance"
                    },
                    new()
                    {
                        AccountId = payableAccount, Debit = 0, Credit = advance.Amount,
                        Description = "Payroll net payable cleared by employee advance"
                    }
                }
            }, userId, EntrySources.EmployeeAdvance,
                // معرّف مصدر حتمي من (السلفة) أو (السلفة، القيد المعكوس السابق) —
                // الفهرس الفريد (source_type, source_id) يمنع تكرار قيد السلفة.
                advance.JournalEntryId is { } previous
                    ? NegativeNetAdvanceSource.Id(advance.Id, previous)
                    : NegativeNetAdvanceSource.Id(advance.Id), ct);
            await _posting.PostAsync(connection, tx, entryId, userId, ct);
            await _runs.MarkNegativeNetAdvancePostedAsync(connection, tx, advance.Id, entryId,
                advancesAccount, userId, ct);
            posted++;
        }
        return posted;
    }

    /// <summary>
    /// عكس قيود سلف الصافي السالب وإلغاء صفوفها عند عكس ترحيل الدورة (إعادة الفتح):
    /// غير المحصَّل فقط — سلفة حُصِّل منها شيء تبقى ديناً قائماً بلا مساس.
    /// </summary>
    private async Task<int> ReverseNegativeNetAdvancesAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid runId, Guid userId, DateTime reversalDate,
        CancellationToken ct)
    {
        var cancelled = await _runs.CancelPostedNegativeNetAdvancesAsync(connection, tx, runId, ct);
        var reversed = 0;
        foreach (var advance in cancelled)
        {
            if (advance.JournalEntryId is not { } entryId) continue;
            await _posting.ReverseAsync(connection, tx, entryId, userId, reversalDate, ct);
            reversed++;
        }
        return reversed;
    }
}

/// <summary>معرّف مصدر قيد سلفة الصافي السالب — حتمي من معرّف السلفة (MD5)،
/// ولإعادة الترحيل بعد العكس يُشتق من (السلفة، القيد المعكوس السابق).</summary>
internal static class NegativeNetAdvanceSource
{
    public static Guid Id(Guid advanceId, Guid? previousEntryId = null)
    {
        var bytes = new byte[previousEntryId is null ? 16 : 32];
        advanceId.ToByteArray().CopyTo(bytes, 0);
        previousEntryId?.ToByteArray().CopyTo(bytes, 16);
        return new Guid(MD5.HashData(bytes));
    }
}
