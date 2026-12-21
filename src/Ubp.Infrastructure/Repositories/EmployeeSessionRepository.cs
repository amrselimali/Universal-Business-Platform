using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مستودع جلسات الموظفين من نقطة البيع (0280).</summary>
public interface IEmployeeSessionRepository
{
    /// <summary>تسجيل جلسة فورًا: مستند + قيد مسودة مربوط بالشفت المفتوح (لا ترحيل الآن).</summary>
    Task<EmployeeSession> CreateAsync(EmployeeSessionInput input, Guid userId,
        CancellationToken ct = default);
    Task<EmployeeSession?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>جلسات الشفت (مسودة ومرحّلة) — تقرير الشفت وتعديل بياناته.</summary>
    Task<IReadOnlyList<EmployeeSession>> ListForShiftAsync(Guid shiftId,
        CancellationToken ct = default);
    /// <summary>جلسات فاتورة نقطة البيع الحالية (قبل الحفظ) برقم الفاتورة المؤقت.</summary>
    Task<IReadOnlyList<EmployeeSession>> ListForCartAsync(Guid branchId, Guid cartToken,
        CancellationToken ct = default);
    /// <summary>حذف جلسة مسودة قبل الترحيل (مع قيدها المسودة).</summary>
    Task<bool> DeleteAsync(Guid id, Guid userId, CancellationToken ct = default);
    /// <summary>ربط جلسات الفاتورة بالحجز الناتج عند إتمام البيع.</summary>
    Task<int> AttachToBookingAsync(Guid cartToken, Guid bookingId, Guid customerId,
        CancellationToken ct = default);
    /// <summary>أجهزة عداد فرع الشفت النشطة لاختيارها في جلسة الموظف (0330).</summary>
    Task<IReadOnlyList<ExecutionMeterAsset>> MeterAssetsAsync(Guid branchId,
        CancellationToken ct = default);
}

/// <summary>
/// جلسة الموظف = خدمة مسجَّلة على حساب الموظف: مدين حساب جلسات الموظفين (إجمالي)،
/// دائن إيراد الخدمة (صافي) وضريبة المخرجات (ضريبة). القيد **مسودة** مربوطة بالشفت
/// ولا يصل للأستاذ إلا عند «اعتماد المراجعة» — 0280.
/// </summary>
public sealed partial class EmployeeSessionRepository : IEmployeeSessionRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;
    public EmployeeSessionRepository(IDbConnectionFactory factory, SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    private sealed class SessionItem
    {
        public Guid Id { get; set; }
        public string NameAr { get; set; } = "";
        public Guid UnitId { get; set; }
        public decimal DefaultPrice { get; set; }
        public decimal TaxRate { get; set; }
        public bool PriceIncludesTax { get; set; }
        public string ItemType { get; set; } = "";
        public bool IsMetered { get; set; }
        public Guid? MeteredAssetId { get; set; }
    }

    private sealed class SessionEmployee
    {
        public Guid Id { get; set; }
        public string NameAr { get; set; } = "";
    }

    /// <summary>معادلات مبلغ الجلسة — نفس معادلات سطور نقطة البيع (بدون خصم).</summary>
    internal static (decimal Net, decimal Tax, decimal Total) Amounts(decimal quantity,
        decimal unitPrice, decimal taxRate, bool priceIncludesTax)
    {
        var gross = Math.Round(quantity * unitPrice, 2, MidpointRounding.AwayFromZero);
        decimal net, tax;
        if (priceIncludesTax && taxRate > 0)
        {
            net = Math.Round(gross / (1 + taxRate / 100m), 2, MidpointRounding.AwayFromZero);
            tax = Math.Round(gross - net, 2, MidpointRounding.AwayFromZero);
        }
        else
        {
            net = gross;
            tax = Math.Round(net * taxRate / 100m, 2, MidpointRounding.AwayFromZero);
        }
        return (net, tax, Math.Round(net + tax, 2, MidpointRounding.AwayFromZero));
    }

    private static async Task<Guid> NeedAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        var id = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key", new { key }, tx,
            cancellationToken: ct));
        return id ?? throw new ValidationAppException("validation.posting_account_missing",
            new Dictionary<string, string> { ["key"] = key, ["module"] = "pos" });
    }
}
