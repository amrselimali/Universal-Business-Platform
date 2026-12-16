using Npgsql;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>قيد الاستحقاق المجمّع لكل فرع داخل الدورة (0309).</summary>
public sealed partial class PayrollPostingService
{
    /// <summary>
    /// ينشئ ويُرحّل قيد استحقاق واحداً لفرع واحد من نتائج الدورة ويحفظ رابطه
    /// (دورة، نوع، فرع). يُرجع <c>false</c> إن كان قيد الفرع موجوداً بالفعل
    /// (حماية التكرار لكل فرع) أو لم يتبقَّ سطر بعد التجميع.
    /// </summary>
    private async Task<bool> PostBranchAccrualAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, PayrollRun run, Guid journalId,
        IReadOnlyDictionary<string, Guid> defaults, Guid branchId,
        IReadOnlyList<PayrollResult> branchResults, DateOnly entryDate, Guid userId,
        CancellationToken ct)
    {
        var existing = await _runs.GetRunJournalLinkAsync(run.Id, AccrualPostingType, branchId, ct);
        if (existing?.JournalEntryId is not null) return false;

        var lines = await BuildAccrualLinesAsync(defaults, branchResults, ct);
        if (lines.Count == 0) return false;

        // إعادة الترحيل بعد العكس: القيد الأصلي يبقى في الفهرس الفريد
        // (source_type, source_id) رغم عكسه، فيُشتق source_id جديد حتمياً من معرّف
        // القيد المعكوس السابق لهذا الفرع — فتبقى حماية التكرار قائمة لكل فرع.
        var reversed = await _runs.GetReversedRunJournalLinkAsync(run.Id, AccrualPostingType,
            branchId, ct);
        var sourceId = reversed?.JournalEntryId is { } previousEntryId
            ? AccrualSourceId(run.Id, branchId, previousEntryId)
            : AccrualSourceId(run.Id, branchId);

        var entryId = Guid.NewGuid();
        await _entries.CreateDraftAsync(connection, tx, entryId, new JournalEntryInput
        {
            JournalId = journalId,
            BranchId = branchId,
            EntryDate = entryDate.ToDateTime(TimeOnly.MinValue),
            Reference = $"PAYROLL-{run.Id:N}",
            Description = $"Payroll accrual {run.SalaryFrom:yyyy-MM-dd} - " +
                $"{run.SalaryTo:yyyy-MM-dd}",
            Lines = lines
        }, userId, EntrySources.Payroll, sourceId, ct);
        await _posting.PostAsync(connection, tx, entryId, userId, ct);
        await _runs.SaveRunJournalLinkAsync(connection, tx, run.Id, branchId, entryId,
            AccrualPostingType, ct);
        return true;
    }

    /// <summary>
    /// سطور قيد الاستحقاق لفرع: نفس حسابات قيد الموظف السابق، مجموعها لكل
    /// (حساب، وصف، اتجاه). المبالغ بالإشارة: الصافي السالب يصبح مديناً على حساب
    /// المستحق فيبقى القيد متوازناً بلا قلب حسابات. حصة صاحب العمل ومصروفها
    /// باحتياطيهما كما كانا، وحسابات الترحيل المطلوبة بلا احتياطي صامت.
    /// </summary>
    private async Task<List<JournalEntryLineInput>> BuildAccrualLinesAsync(
        IReadOnlyDictionary<string, Guid> defaults, IReadOnlyList<PayrollResult> results,
        CancellationToken ct)
    {
        var expenseAccount = NeedAccount(defaults, PostingKeys.PayrollSalaryExpense);
        var payableAccount = NeedAccount(defaults, PostingKeys.PayrollPayable);
        var taxAccount = NeedAccount(defaults, PostingKeys.PayrollTaxPayable);
        var deductionsAccount = NeedAccount(defaults, PostingKeys.PayrollDeductionsPayable);

        var totals = new Dictionary<(Guid Account, string Description, bool Debit), decimal>();
        void AddSigned(Guid account, decimal amount, string description, bool credit)
        {
            if (amount == 0) return;
            var asCredit = credit ? amount > 0 : amount < 0;
            var key = (account, description, !asCredit);
            totals[key] = totals.GetValueOrDefault(key) + Math.Abs(amount);
        }

        foreach (var result in results)
        {
            var details = await _runs.ListResultDetailsAsync(result.Id, ct);
            decimal AmountOf(params string[] codes) => details
                .Where(d => codes.Contains(d.ItemCode, StringComparer.OrdinalIgnoreCase))
                .Sum(d => d.Amount);

            var tax = AmountOf("INCOME_TAX");
            var insurance = AmountOf("SOCIAL_INSURANCE_EMPLOYEE", "HEALTH_INSURANCE_EMPLOYEE");
            var employerCost = AmountOf("EMPLOYER_COST");
            var otherDeductions = result.GrossAmount - result.NetAmount - tax - insurance;
            var employerShare = Math.Max(0, employerCost - result.GrossAmount);

            AddSigned(expenseAccount, result.GrossAmount, "Payroll salary expense", credit: false);
            AddSigned(payableAccount, result.NetAmount, "Payroll net payable", credit: true);
            AddSigned(taxAccount, tax, "Income tax payable", credit: true);
            AddSigned(deductionsAccount, otherDeductions, "Other deductions payable", credit: true);
            if (insurance != 0 || employerShare > 0)
            {
                var employerPayable = NeedAccount(defaults, PostingKeys.PayrollEmployerPayable);
                AddSigned(employerPayable, insurance,
                    "Social/health insurance payable (employee share)", credit: true);
                if (employerShare > 0)
                {
                    var employerExpense = Optional(defaults, PostingKeys.PayrollEmployerExpense)
                        ?? expenseAccount;
                    AddSigned(employerExpense, employerShare,
                        "Employer contributions expense", credit: false);
                    AddSigned(employerPayable, employerShare,
                        "Employer contributions payable", credit: true);
                }
            }
        }

        return totals.Where(pair => pair.Value != 0)
            .Select(pair => new JournalEntryLineInput
            {
                AccountId = pair.Key.Account,
                Debit = pair.Key.Debit ? pair.Value : 0,
                Credit = pair.Key.Debit ? 0 : pair.Value,
                Description = pair.Key.Description
            }).ToList();
    }
}
