using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// المرحلة 3 من توصيات مراجعة المرتبات: قسائم جماعية لكل موظفي
/// الدورة دفعة واحدة وإيصالات صرف — قراءة فقط من نتائج الدورة
/// ودفعاتها المسجلة، بلا أي إعادة حساب. ترتيب الكشف نفسه
/// (الكود اليدوي) من RegisterAsync، وسطور كل قسيمة من المصدر
/// الواحد PayslipAsync فتطابق القسيمة الفردية بالحرف، مع احترام
/// تجميع البنود المختار من الشاشة إن مُرِّر.
/// </summary>
public sealed partial class PayrollReportingService
{
    public async Task<IReadOnlyList<PayrollBulkPayslip>> BulkPayslipsAsync(
        Guid runId, IReadOnlyCollection<string>? groupItemCodes = null,
        string? groupLabel = null, CancellationToken ct = default,
        ActorContext? actor = null) =>
        await BulkPayslipsAsync(runId, groupItemCodes is { Count: > 0 }
            ? new[]
            {
                new PayrollReportGrouping
                {
                    Name = groupLabel ?? "",
                    ItemCodes = groupItemCodes.ToList()
                }
            }
            : Array.Empty<PayrollReportGrouping>(), ct, actor);

    /// <summary>قسائم جماعية بأكثر من سطر تجميع (0310) كما عرّفها المستخدم.</summary>
    public async Task<IReadOnlyList<PayrollBulkPayslip>> BulkPayslipsAsync(
        Guid runId, IReadOnlyList<PayrollReportGrouping>? groups,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        // الطباعة الجماعية بلا المحجوبين بلا صلاحية (0326).
        await ResolveSeniorAsync(actor, ct);
        var register = await _reports.RegisterAsync(runId, ct);
        var result = new List<PayrollBulkPayslip>(register.Count);
        foreach (var row in register)
        {
            var lines = await PayslipAsync(runId, row.EmployeeId, ct);
            result.Add(new PayrollBulkPayslip
            {
                Row = row,
                Lines = PayrollPayslipGrouping.Group(lines, groups)
            });
        }
        return result;
    }

    /// <summary>
    /// إيصالات صرف الدورة بترتيب الكشف، أو إيصال موظف واحد إن
    /// حُدد — الصافي من النتيجة والدفعات كما سُجلت؛ موظف بلا دفعات
    /// مسجلة يظهر إيصالاً بخانات فارغة للكتابة اليدوية.
    /// </summary>
    public async Task<IReadOnlyList<PayrollPaymentReceipt>> PaymentReceiptsAsync(
        Guid runId, Guid? employeeId = null, CancellationToken ct = default,
        ActorContext? actor = null)
    {
        // إيصال موظف بعينه: المحجوب مرفوض إلا إيصال ذاته (0326)؛
        // الجماعي بلا محجوبين بلا صلاحية.
        bool includeSenior;
        if (employeeId is { } target)
            includeSenior = await EnsurePayslipVisibleAsync(actor, target, ct);
        else
        {
            await ResolveSeniorAsync(actor, ct);
            includeSenior = false;
        }
        var register = await _reports.RegisterAsync(runId, ct, includeSenior);
        var payments = await _runs.ListPaymentsAsync(runId, ct);
        return register
            .Where(row => employeeId is null || row.EmployeeId == employeeId)
            .Select(row => new PayrollPaymentReceipt
            {
                Row = row,
                Payments = payments.Where(p => p.EmployeeId == row.EmployeeId).ToList()
            })
            .ToList();
    }
}
