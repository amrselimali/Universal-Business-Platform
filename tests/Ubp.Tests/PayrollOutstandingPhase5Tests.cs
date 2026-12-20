using System.Reflection;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// المرحلة 5 من توصيات مراجعة المرتبات: تقرير قروض وجزاءات مستحقة
/// بفلاتر الفرع والموظف والنوع والحالة وإجماليات وتصدير CSV.
/// المثال محسوب يدوياً كما في 2026-12-16:
/// قرض A: 3000−1000=2000 مستحق، قسطه التالي 500 في 2027-01-01.
/// قرض B: 1200−300=900 متأخر كله (قسطان 450+450)، أقدم قسط 450.
/// جزاء C: 800−800=0 مسدد بالكامل. جزاء D بلا خطة: 600−100=500
/// متأخر من تاريخ مستنده 2026-12-01. قرض E ملغي 5000. قرض F مسودة
/// 2000 قيد الاعتماد. جزاء G: 400−150=250 مستحق قسطه اليوم 250.
/// قرض H: 1000−900=100 وقسطه المتأخر 400 يُسقف بالمتبقي 100.
/// الافتراضي (مستحق+متأخر) = A,B,D,G,H: إجمالي 6200، مسدد 2450،
/// متبقٍّ 3750، متأخر 1500.
/// </summary>
public sealed class PayrollOutstandingPhase5Tests
{
    private static readonly DateOnly AsOf = new(2026, 12, 16);
    private static readonly Guid Branch1 = Guid.NewGuid();
    private static readonly Guid Branch2 = Guid.NewGuid();
    private static readonly Guid Emp1 = Guid.NewGuid();
    private static readonly Guid Emp2 = Guid.NewGuid();
    private static readonly Guid Emp3 = Guid.NewGuid();

    private static PayrollOutstandingRow Row(
        Guid employee, string code, int? manual, Guid branch, string kind,
        string docNo, DateOnly docDate, string? rawStatus,
        decimal total, decimal paid, bool hasPlan,
        decimal? nextRemaining = null, DateOnly? nextDue = null,
        decimal overdueInstallments = 0m) => new()
    {
        Id = Guid.NewGuid(), EmployeeId = employee, EmployeeCode = code,
        EmployeeNameAr = "موظف " + code, ManualSortCode = manual?.ToString(),
        BranchId = branch, BranchName = branch == Branch1 ? "فرع أول" : "فرع ثانٍ",
        Kind = kind, DocNo = docNo, DocDate = docDate, RawStatus = rawStatus,
        TotalAmount = total, PaidAmount = paid, HasPlan = hasPlan,
        NextInstallmentRemaining = nextRemaining,
        NextInstallmentDueDate = nextDue,
        OverdueInstallmentRemaining = overdueInstallments
    };

    // نسخ جديدة كل مرة: البناء يشتق الحالة على السطر نفسه.
    private static List<PayrollOutstandingRow> Rows() => new()
    {
        Row(Emp1, "E1", 2, Branch1, "loan", "A", new DateOnly(2026, 10, 1),
            "posted", 3000m, 1000m, true, 500m, new DateOnly(2027, 1, 1)),
        Row(Emp2, "E2", 1, Branch1, "loan", "B", new DateOnly(2026, 8, 1),
            "posted", 1200m, 300m, true, 450m, new DateOnly(2026, 11, 1), 900m),
        Row(Emp1, "E1", 2, Branch2, "penalty", "C", new DateOnly(2026, 9, 1),
            null, 800m, 800m, false),
        Row(Emp3, "E3", null, Branch1, "penalty", "D", new DateOnly(2026, 12, 1),
            null, 600m, 100m, false),
        Row(Emp2, "E2", 1, Branch1, "loan", "E", new DateOnly(2026, 7, 1),
            "cancelled", 5000m, 0m, true, 1000m, new DateOnly(2026, 8, 1), 1000m),
        Row(Emp3, "E3", null, Branch1, "loan", "F", new DateOnly(2026, 12, 10),
            "draft", 2000m, 0m, false),
        Row(Emp2, "E2", 1, Branch1, "penalty", "G", new DateOnly(2026, 11, 15),
            null, 400m, 150m, true, 250m, AsOf),
        Row(Emp1, "E1", 2, Branch1, "loan", "H", new DateOnly(2026, 9, 1),
            "posted", 1000m, 900m, true, 400m, new DateOnly(2026, 10, 1), 400m)
    };

    private static PayrollOutstandingReport Build(PayrollOutstandingFilter filter) =>
        PayrollOutstandingReport.Build(Rows(), filter, AsOf);

    [Fact]
    public void Default_filter_shows_due_and_overdue_only_with_hand_totals()
    {
        var report = Build(new PayrollOutstandingFilter());

        // ترتيب الكود اليدوي: E2(1) ثم E1(2) ثم غير المرقّم E3.
        Assert.Equal(new[] { "B", "G", "H", "A", "D" },
            report.Rows.Select(r => r.DocNo));
        Assert.Equal(6200m, report.TotalAmount);
        Assert.Equal(2450m, report.PaidAmount);
        Assert.Equal(3750m, report.RemainingAmount);
        Assert.Equal(1500m, report.OverdueAmount);
        // المسدد والملغي وقيد الاعتماد لا تظهر كمستحقة.
        Assert.DoesNotContain(report.Rows, r => r.DocNo is "C" or "E" or "F");
    }

    [Fact]
    public void Derived_status_next_installment_and_caps_match_hand_example()
    {
        var rows = Build(new PayrollOutstandingFilter { Status = "all" }).Rows
            .ToDictionary(r => r.DocNo!);

        Assert.Equal("outstanding", rows["A"].Status);
        Assert.Equal(2000m, rows["A"].RemainingAmount);
        Assert.Equal(500m, rows["A"].NextInstallmentAmount);
        Assert.Equal(new DateOnly(2027, 1, 1), rows["A"].NextDueDate);
        Assert.Equal(0m, rows["A"].OverdueAmount);

        Assert.Equal("overdue", rows["B"].Status);
        Assert.Equal(900m, rows["B"].RemainingAmount);
        Assert.Equal(450m, rows["B"].NextInstallmentAmount);
        Assert.Equal(900m, rows["B"].OverdueAmount);

        Assert.Equal("settled", rows["C"].Status);
        Assert.Equal(0m, rows["C"].RemainingAmount);
        Assert.Null(rows["C"].NextInstallmentAmount);

        // بلا خطة: المتبقي كله مستحق بتاريخ المستند ومتأخر بعده.
        Assert.Equal("overdue", rows["D"].Status);
        Assert.Equal(500m, rows["D"].NextInstallmentAmount);
        Assert.Equal(new DateOnly(2026, 12, 1), rows["D"].NextDueDate);
        Assert.Equal(500m, rows["D"].OverdueAmount);

        Assert.Equal("cancelled", rows["E"].Status);
        Assert.Equal(0m, rows["E"].OverdueAmount);
        Assert.Null(rows["E"].NextInstallmentAmount);
        Assert.Equal("pending", rows["F"].Status);

        // قسط يستحق اليوم ليس متأخراً.
        Assert.Equal("outstanding", rows["G"].Status);
        Assert.Equal(250m, rows["G"].NextInstallmentAmount);
        Assert.Equal(0m, rows["G"].OverdueAmount);

        // القسط والمتأخر يُسقفان بالمتبقي الكلي كما في محرك الخصم.
        Assert.Equal("overdue", rows["H"].Status);
        Assert.Equal(100m, rows["H"].RemainingAmount);
        Assert.Equal(100m, rows["H"].NextInstallmentAmount);
        Assert.Equal(100m, rows["H"].OverdueAmount);
    }

    [Fact]
    public void Branch_employee_kind_and_status_filters()
    {
        Assert.Equal(new[] { "C" }, Build(new PayrollOutstandingFilter
            { BranchId = Branch2, Status = "all" }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "H", "A" }, Build(new PayrollOutstandingFilter
            { EmployeeId = Emp1 }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "G", "D" }, Build(new PayrollOutstandingFilter
            { Kind = "penalty" }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "B", "H", "A" }, Build(new PayrollOutstandingFilter
            { Kind = "loan" }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "G", "A" }, Build(new PayrollOutstandingFilter
            { Status = "outstanding" }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "B", "H", "D" }, Build(new PayrollOutstandingFilter
            { Status = "overdue" }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "C" }, Build(new PayrollOutstandingFilter
            { Status = "settled" }).Rows.Select(r => r.DocNo));
        Assert.Equal(new[] { "E" }, Build(new PayrollOutstandingFilter
            { Status = "cancelled" }).Rows.Select(r => r.DocNo));
        Assert.Equal(8, Build(new PayrollOutstandingFilter
            { Status = "all" }).Rows.Count);
        // قيمة حالة غير معروفة ترجع للافتراضي المستحق+المتأخر.
        Assert.Equal(5, Build(new PayrollOutstandingFilter
            { Status = "bogus" }).Rows.Count);
    }

    [Fact]
    public void Csv_matches_displayed_rows_totals_and_opens_arabic_in_excel()
    {
        var report = Build(new PayrollOutstandingFilter());
        var labels = new PayrollOutstandingCsvLabels(
            "الكود", "الموظف", "الفرع", "النوع", "رقم المستند", "التاريخ",
            "الإجمالي", "المسدد", "المتبقي", "القسط التالي", "الاستحقاق",
            "المتأخر", "الحالة", "الإجمالي",
            kind => kind == "penalty" ? "جزاء" : "قرض/سلفة",
            status => status switch
            {
                "overdue" => "متأخر",
                "outstanding" => "مستحق",
                _ => status
            });
        var csv = report.ToCsv(labels);

        Assert.StartsWith("\uFEFF", csv); // BOM لفتح العربية في Excel
        var lines = csv.TrimEnd().Split('\n')
            .Select(l => l.TrimEnd('\r')).ToList();
        Assert.Equal(report.Rows.Count + 2, lines.Count); // عناوين + صفوف + إجمالي
        Assert.Contains("موظف E2", lines[1]);
        Assert.Contains("1200.00", lines[1]);
        Assert.Contains("900.00", lines[1]);
        Assert.Contains("متأخر", lines[1]);
        var totals = lines[^1];
        Assert.Contains("6200.00", totals);
        Assert.Contains("2450.00", totals);
        Assert.Contains("3750.00", totals);
        Assert.Contains("1500.00", totals);
        // لا مسدد ولا ملغي في تصدير الافتراضي.
        Assert.DoesNotContain("\"C\"", csv);
        Assert.DoesNotContain("\"E\"", csv);
    }

    // غير مختومة: DispatchProxy يرفض النوع المختوم وقت التشغيل.
    private class FakeProxy : DispatchProxy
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
        var reports = Fake<IPayrollReportingRepository>((name, _) => name switch
        {
            nameof(IPayrollReportingRepository.OutstandingDeductionsAsync) =>
                Task.FromResult<IReadOnlyList<PayrollOutstandingRow>>(Rows()),
            _ => throw new NotImplementedException(name)
        });
        var runs = Fake<IPayrollRunRepository>(
            (name, _) => throw new NotImplementedException(name));
        var statutory = Fake<IPayrollStatutoryRepository>(
            (name, _) => throw new NotImplementedException(name));
        return new PayrollReportingService(reports, runs, statutory);
    }

    [Fact]
    public async Task Service_scopes_rows_to_actor_branches()
    {
        var service = Service();
        var branchUser = new ActorContext
        {
            UserId = Guid.NewGuid(), AllowedBranchIds = new[] { Branch1 }
        };
        var scoped = await service.OutstandingDeductionsAsync(branchUser,
            new PayrollOutstandingFilter { Status = "all" }, AsOf);
        Assert.All(scoped.Rows, r => Assert.Equal(Branch1, r.BranchId));
        Assert.Equal(7, scoped.Rows.Count); // كلها إلا جزاء الفرع الثاني C

        // طلب فرع خارج النطاق صراحة لا يُظهر سطوره.
        var outside = await service.OutstandingDeductionsAsync(branchUser,
            new PayrollOutstandingFilter { BranchId = Branch2, Status = "all" },
            AsOf);
        Assert.Empty(outside.Rows);

        var superAdmin = new ActorContext
        { UserId = Guid.NewGuid(), IsSuperAdmin = true };
        var all = await service.OutstandingDeductionsAsync(superAdmin,
            new PayrollOutstandingFilter { Status = "all" }, AsOf);
        Assert.Equal(8, all.Rows.Count);
    }
}
