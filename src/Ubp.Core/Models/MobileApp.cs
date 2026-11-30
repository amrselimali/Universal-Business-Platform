namespace Ubp.Core.Models;

/// <summary>إعدادات أبلكيشن الموظفين كما تُحفظ لكل شركة (شاشة «إعدادات أبلكيشن الموبايل») — 0225.</summary>
public sealed class MobileAppConfig
{
    public List<MobileScreenConfig> Screens { get; set; } = new();
}

public sealed class MobileScreenConfig
{
    public string Key { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>مفاتيح الأعمدة الظاهرة بالترتيب.</summary>
    public List<string> Columns { get; set; } = new();
    /// <summary>العمليات المسموحة من الموبايل (فوق صلاحية اليوزر، لا بديلًا عنها).</summary>
    public List<string> Actions { get; set; } = new();
}

public sealed record MobileOption(string Key, string Label, bool Default);

public sealed record MobileScreenDefinition(string Key, string Label, string ScreenCode,
    IReadOnlyList<MobileOption> Columns, IReadOnlyList<MobileOption> Actions);

/// <summary>
/// كتالوج شاشات الأبلكيشن: كل شاشة تُضاف هنا تظهر تلقائيًا في شاشة الإعدادات على الويب.
/// الأعمدة تُرسل للأبلكيشن بعناوينها وقيمها المنسقة، فإضافة عمود جديد لا تحتاج تحديث الأبلكيشن.
/// </summary>
public static class MobileAppCatalog
{
    public const string Reservations = "reservations";
    public const string ActionExecute = "execute";

    public static readonly IReadOnlyList<MobileScreenDefinition> Screens = new[]
    {
        new MobileScreenDefinition(Reservations, "الخدمات المحجوزة", Ubp.Core.Security.ScreenCodes.Reservations,
            new[]
            {
                new MobileOption("customer", "اسم العميل", true),
                new MobileOption("item", "الخدمة", true),
                new MobileOption("remaining", "المتبقي", true),
                new MobileOption("due", "المستحق على العميل", true),
                new MobileOption("customer_code", "كود العميل", false),
                new MobileOption("booking_no", "رقم الحجز", false),
                new MobileOption("booking_date", "تاريخ الحجز", false),
                new MobileOption("booked", "المحجوز", false),
                new MobileOption("consumed", "المستهلك", false),
                new MobileOption("unit_price", "سعر الوحدة", false),
                new MobileOption("value", "قيمة الحجز", false),
                new MobileOption("paid", "المسدد", false),
                new MobileOption("expiry", "انتهاء العرض", false),
                new MobileOption("branch", "الفرع", false),
                new MobileOption("notes", "ملاحظات الحجز", false)
            },
            new[] { new MobileOption(ActionExecute, "تنفيذ جلسة", true) })
    };

    public static MobileScreenDefinition? Find(string key) =>
        Screens.FirstOrDefault(s => s.Key == key);

    /// <summary>
    /// يطابق الإعداد المحفوظ مع الكتالوج: شاشة ناقصة تأخذ الافتراضي، ومفاتيح غير معروفة تُحذف،
    /// وترتيب الأعمدة المحفوظ يُحترم.
    /// </summary>
    public static MobileAppConfig Normalize(MobileAppConfig? saved)
    {
        var result = new MobileAppConfig();
        foreach (var definition in Screens)
        {
            var stored = saved?.Screens.FirstOrDefault(s => s.Key == definition.Key);
            if (stored is null)
            {
                result.Screens.Add(new MobileScreenConfig
                {
                    Key = definition.Key, Enabled = true,
                    Columns = definition.Columns.Where(c => c.Default).Select(c => c.Key).ToList(),
                    Actions = definition.Actions.Where(a => a.Default).Select(a => a.Key).ToList()
                });
                continue;
            }
            var columnKeys = definition.Columns.Select(c => c.Key).ToHashSet();
            var actionKeys = definition.Actions.Select(a => a.Key).ToHashSet();
            result.Screens.Add(new MobileScreenConfig
            {
                Key = definition.Key, Enabled = stored.Enabled,
                Columns = stored.Columns.Where(columnKeys.Contains).Distinct().ToList(),
                Actions = stored.Actions.Where(actionKeys.Contains).Distinct().ToList()
            });
        }
        return result;
    }
}

/// <summary>عمود كما يُرسل للأبلكيشن.</summary>
public sealed record MobileColumn(string Key, string Label);

/// <summary>صف خدمة محجوزة للأبلكيشن: معرّفات للعمليات + قيم الأعمدة المختارة منسقة كنص.</summary>
public sealed class MobileReservationItem
{
    public Guid BookingLineId { get; set; }
    public Guid BranchId { get; set; }
    public decimal RemainingQty { get; set; }
    public Dictionary<string, string?> Values { get; set; } = new();
}

public sealed class MobileReservationPage
{
    public IReadOnlyList<MobileColumn> Columns { get; set; } = Array.Empty<MobileColumn>();
    public IReadOnlyList<MobileReservationItem> Items { get; set; } = Array.Empty<MobileReservationItem>();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

public sealed class MobileExecutionForm
{
    public Guid BookingLineId { get; set; }
    public string CustomerName { get; set; } = "";
    public string ItemName { get; set; } = "";
    public decimal RemainingQty { get; set; }
    public bool EmployeeRequired { get; set; }
    public Guid? DefaultEmployeeId { get; set; }
    public bool MeterRequired { get; set; }
    public string UnitsLabel { get; set; } = "";
    public IReadOnlyList<MobileOptionItem> Employees { get; set; } = Array.Empty<MobileOptionItem>();
    public IReadOnlyList<MobileOptionItem> MeterAssets { get; set; } = Array.Empty<MobileOptionItem>();
}

public sealed record MobileOptionItem(Guid Id, string Name);

public sealed class MobileExecuteRequest
{
    public decimal Quantity { get; set; }
    public Guid? EmployeeId { get; set; }
    public Guid? MeteredAssetId { get; set; }
    public decimal MeterUnits { get; set; }
}
