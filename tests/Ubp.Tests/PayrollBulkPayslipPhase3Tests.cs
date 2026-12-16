using System.Reflection;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 3 من توصيات مراجعة المرتبات: قسائم جماعية لكل موظفي
/// الدورة بترتيب الكشف (الكود اليدوي) من مصدر القسيمة الفردية
/// نفسه، وإيصال صرف بالدفعات المسجلة كما هي — بلا إعادة حساب.
/// </summary>
public sealed class PayrollBulkPayslipPhase3Tests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private static readonly Guid Emp1 = Guid.NewGuid();
    private static readonly Guid Emp2 = Guid.NewGuid();
    private static readonly Guid Emp3 = Guid.NewGuid();

    private static PayrollRegisterRow Row(Guid id, string code, decimal net) => new()
    {
        EmployeeId = id, Code = code, NameAr = "موظف " + code,
        BranchName = "فرع", CurrencyCode = "EGP",
        GrossAmount = net + 500m, DeductionsAmount = 500m, NetAmount = net,
        CalculationVersion = "v1"
    };

    private static IReadOnlyList<PayrollRegisterRow> Register() => new[]
    {
        Row(Emp2, "E2", 1700m), Row(Emp1, "E1", 1886.75m), Row(Emp3, "E3", 900m)
    };

    private static IReadOnlyList<PayrollPayslipRow> Lines(Guid employeeId) =>
        employeeId == Emp1
            ? new[]
            {
                new PayrollPayslipRow { ItemCode = "BASIC", ItemNameAr = "الأساسي", Amount = 2000m },
                new PayrollPayslipRow { ItemCode = "ALLOW", ItemNameAr = "بدل انتقال", Amount = 386.75m },
                new PayrollPayslipRow { ItemCode = "EMPLOYER_COST", Amount = 2886.75m },
                new PayrollPayslipRow { ItemCode = "TAX", ItemNameAr = "ضريبة", Amount = -500m }
            }
            : new[]
            {
                new PayrollPayslipRow { ItemCode = "BASIC", ItemNameAr = "الأساسي", Amount = 1000m }
            };

    private sealed class FakeProxy : DispatchProxy
    {
        public required Func<string, object?[], object?> Handler { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Handler(targetMethod!.Name, args ?? Array.Empty<object?>());
    }

    private static T Fake<T>(Func<string, object?[], object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    private static PayrollReportingService Service()
    {
        var reports = Fake<IPayrollReportingRepository>((name, args) => name switch
        {
            nameof(IPayrollReportingRepository.RegisterAsync) =>
                Task.FromResult(Register()),
            nameof(IPayrollReportingRepository.PayslipAsync) =>
                Task.FromResult(Lines((Guid)args[1]!)),
            _ => throw new NotImplementedException(name)
        });
        var runs = Fake<IPayrollRunRepository>((name, _) => name switch
        {
            nameof(IPayrollRunRepository.ListPaymentsAsync) =>
                Task.FromResult<IReadOnlyList<PayrollPayment>>(new[]
                {
                    new PayrollPayment
                    {
                        EmployeeId = Emp1, Amount = 1886.75m, CurrencyCode = "EGP",
                        PaymentMethodCode = "CASH", MethodNameAr = "نقدي",
                        TreasuryName = "الخزينة الرئيسية",
                        PaidAt = new DateTime(2026, 12, 31)
                    },
                    new PayrollPayment
                    {
                        EmployeeId = Emp2, Amount = 1000m, CurrencyCode = "EGP",
                        PaymentMethodCode = "BANK"
                    }
                }),
            _ => throw new NotImplementedException(name)
        });
        var statutory = Fake<IPayrollStatutoryRepository>(
            (name, _) => throw new NotImplementedException(name));
        return new PayrollReportingService(reports, runs, statutory);
    }

    [Fact]
    public async Task Bulk_payslips_keep_register_order_and_total_net()
    {
        var bulk = await Service().BulkPayslipsAsync(RunId);

        Assert.Equal(new[] { "E2", "E1", "E3" }, bulk.Select(b => b.Row.Code));
        Assert.Equal(Register().Sum(r => r.NetAmount),
            bulk.Sum(b => b.Row.NetAmount));
        Assert.Equal(4486.75m, bulk.Sum(b => b.Row.NetAmount));
    }

    [Fact]
    public async Task Bulk_payslip_matches_individual_payslip_exactly()
    {
        var service = Service();
        var bulk = await service.BulkPayslipsAsync(RunId);
        var individual = await service.PayslipAsync(RunId, Emp1);
        var inBulk = bulk.Single(b => b.Row.EmployeeId == Emp1).Lines;

        Assert.Equal(individual.Select(l => (l.ItemCode, l.Amount)),
            inBulk.Select(l => (l.ItemCode, l.Amount)));
        // الأسس المعلوماتية مخفية في الجماعية كما في الفردية.
        Assert.DoesNotContain(inBulk, l => l.ItemCode == "EMPLOYER_COST");
        Assert.Equal(1886.75m, inBulk.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Bulk_payslips_respect_selected_grouping()
    {
        var bulk = await Service().BulkPayslipsAsync(RunId,
            new[] { "BASIC", "ALLOW" }, "بنود مجمعة");
        var lines = bulk.Single(b => b.Row.EmployeeId == Emp1).Lines;

        Assert.Equal(2, lines.Count);
        Assert.True(lines[0].IsGroup);
        Assert.Equal("بنود مجمعة", lines[0].ItemNameAr);
        Assert.Equal(2386.75m, lines[0].Amount);
        Assert.Equal("TAX", lines[1].ItemCode);
        // التجميع لا يغير مجموع السطور ولا الصافي.
        Assert.Equal(1886.75m, lines.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Receipts_show_recorded_payments_and_blank_for_unpaid()
    {
        var receipts = await Service().PaymentReceiptsAsync(RunId);

        Assert.Equal(new[] { "E2", "E1", "E3" },
            receipts.Select(r => r.Row.Code));
        var paid = receipts.Single(r => r.Row.EmployeeId == Emp1);
        Assert.Equal(1886.75m, paid.PaidTotal);
        Assert.Equal(0m, paid.Remaining);
        Assert.Equal("الخزينة الرئيسية", paid.Payments[0].TreasuryName);

        var partial = receipts.Single(r => r.Row.EmployeeId == Emp2);
        Assert.Equal(1000m, partial.PaidTotal);
        Assert.Equal(700m, partial.Remaining);

        // بلا دفعات مسجلة: إيصال بخانات فارغة — لا بيانات مخترعة.
        var unpaid = receipts.Single(r => r.Row.EmployeeId == Emp3);
        Assert.Empty(unpaid.Payments);
        Assert.Equal(900m, unpaid.Remaining);

        var single = await Service().PaymentReceiptsAsync(RunId, Emp3);
        Assert.Single(single);
        Assert.Equal(Emp3, single[0].Row.EmployeeId);
    }

    [Fact]
    public void Grouping_without_matching_codes_leaves_lines_untouched()
    {
        var lines = Lines(Emp1);
        Assert.Same(lines, PayrollPayslipGrouping.Group(lines, null, "x"));
        Assert.Same(lines, PayrollPayslipGrouping.Group(lines,
            new[] { "NOPE" }, "x"));
    }
}
