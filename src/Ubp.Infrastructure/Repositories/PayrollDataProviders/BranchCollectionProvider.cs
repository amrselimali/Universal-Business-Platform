using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تنبيهات يقرأها المزود أثناء الدورة ويعيدها بعدها — 0291.
/// لا تغيير في عقد IPayrollDataProvider: المزود الذي لا ينفّذ هذه الواجهة
/// لا يتغير سلوكه إطلاقاً.
/// </summary>
public interface IPayrollDataProviderNotes
{
    /// <summary>يعيد التنبيهات المتراكمة ويُفرغها (مرة واحدة لكل دورة).</summary>
    IReadOnlyList<PayrollIssueText> DrainNotes();
}

/// <summary>
/// مزود تحصيل الفرع — متغير BRANCH_COLLECTION_TOTAL، وهو نفسه سطر
/// «الإيراد النقدي» في تقرير الإيرادات وأساس رسم إدارة الفرع في المرتبات.
/// بقرار صاحب المشروع 2026-12-26 أصبح بنفس منطق «تحصيلات الشفتات» حرفيًا
/// لنفس الفرع والفترة، من المصدر الواحد ShiftCollectionsSql: مجموع
/// ReceiptsTotal للشفتات المفتوحة داخل الفترة بأي حالة (أحدث 300)، إيصالات
/// نوافذها وسند تسوية العميلة بالسالب وجلسات الموظفين المرتبطة، بلا
/// تحميلات ولا تسويات عملاء/دكتور إضافية، والشفت المفتوح داخل الحساب.
/// لا يُقسم المبلغ بين أحد: كل مدير يقرأ كامل تحصيل فرعه بنسبته.
/// </summary>
public sealed class BranchCollectionPayrollDataProvider
    : PayrollDataProviderBase, IPayrollDataProviderNotes
{
    public BranchCollectionPayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.BranchCollection.Code;
    public override string VariableName =>
        PayrollProviderCatalog.BranchCollection.VariableName;

    public override async Task<decimal> ReadAsync(PayrollProviderQuery query,
        CancellationToken ct = default)
    {
        if (query.BranchId is not { } branchId) return 0m;
        await using var connection = await Factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
            ShiftCollectionsSql.PeriodTotalSql(),
            new { branchId, from = query.From, to = query.To },
            cancellationToken: ct));
    }

    // الشفت المفتوح داخل الحساب بالمنطق الجديد، فلا تنبيه عنه.
    public IReadOnlyList<PayrollIssueText> DrainNotes() => [];
}
