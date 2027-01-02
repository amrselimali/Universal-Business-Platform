namespace Ubp.Core.Models;

/// <summary>
/// تجميع سطور تقرير الشفت للعرض فقط: نفس الحجز ونفس الخدمة ونفس منفّذ الخدمة
/// في سطر واحد يجمع الإيراد والتحصيل والكمية وعدد النبضات. كل حجز سطر لوحده
/// وكل منفّذ سطر لوحده، والحالات الخاصة (تحميل، محوّلة، دكتور خارجي، تسوية،
/// دفعة مقدمة، جلسة موظف/هدية) تفضل مميزة في سطرها. لا تغيير في أي حساب:
/// مجموع المحصّل والإيراد قبل التجميع وبعده واحد، وحالة السداد كما هي على الحجز.
/// </summary>
public static class ShiftReportGrouping
{
    private static bool IsExecution(ShiftCollectionRow r) =>
        r.Source is "تنفيذ خدمة محجوزة" or "خدمة علاجية";
    private static bool IsCollection(ShiftCollectionRow r) => r.Source == "تحصيل/قبض";
    private static bool Eligible(ShiftCollectionRow r) =>
        (IsExecution(r) || IsCollection(r)) && r.BookingId is not null && r.ItemId is not null;

    public static List<ShiftCollectionRow> Group(IReadOnlyList<ShiftCollectionRow> lines)
    {
        // مجموعات التنفيذ: حجز + خدمة + منفّذ (+ سعر الوحدة والشكوى حتى لا يختلط عرضان).
        var execGroups = new Dictionary<string, List<ShiftCollectionRow>>();
        foreach (var r in lines.Where(r => Eligible(r) && IsExecution(r)))
        {
            var key = ExecKey(r);
            if (!execGroups.TryGetValue(key, out var list)) execGroups[key] = list = new();
            list.Add(r);
        }
        // تحصيلات كل حجز+خدمة مجمّعة، وتُلصق بسطر التنفيذ إن كان منفّذه واحداً فقط؛
        // مع أكثر من منفّذ يبقى التحصيل سطراً لوحده حتى لا يُنسب لمنفّذ بعينه.
        var collections = new Dictionary<string, List<ShiftCollectionRow>>();
        foreach (var r in lines.Where(r => Eligible(r) && IsCollection(r)))
        {
            var key = BookingItemKey(r);
            if (!collections.TryGetValue(key, out var list)) collections[key] = list = new();
            list.Add(r);
        }
        var execKeysByBookingItem = execGroups
            .GroupBy(kv => BookingItemKey(kv.Value[0]))
            .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());

        var result = new List<ShiftCollectionRow>();
        var emittedExec = new HashSet<string>();
        var emittedCollection = new HashSet<string>();
        foreach (var r in lines)
        {
            if (!Eligible(r)) { result.Add(r); continue; }
            var biKey = BookingItemKey(r);
            if (IsExecution(r))
            {
                var key = ExecKey(r);
                if (!emittedExec.Add(key)) continue;
                var group = execGroups[key];
                var attach = execKeysByBookingItem[biKey].Count == 1
                    && collections.TryGetValue(biKey, out var cols) ? cols : null;
                if (attach is not null) emittedCollection.Add(biKey);
                result.Add(Merge(group, attach));
            }
            else
            {
                if (execKeysByBookingItem.TryGetValue(biKey, out var keys) && keys.Count == 1)
                    continue; // سيظهر مدمجاً في سطر التنفيذ
                if (!emittedCollection.Add(biKey)) continue;
                result.Add(Merge(collections[biKey], null));
            }
        }
        return result;
    }

    private static string BookingItemKey(ShiftCollectionRow r) => $"{r.BookingId}|{r.ItemId}";
    private static string ExecKey(ShiftCollectionRow r) =>
        $"{BookingItemKey(r)}|{r.EmployeeId}|{r.UnitPrice}|{r.ComplaintEmployeeName}";

    private static ShiftCollectionRow Merge(
        List<ShiftCollectionRow> rows, List<ShiftCollectionRow>? collections)
    {
        var all = collections is null ? rows : rows.Concat(collections).ToList();
        if (all.Count == 1) return all[0];
        var first = rows[0];
        var merged = new ShiftCollectionRow
        {
            CustomerName = first.CustomerName, CustomerId = first.CustomerId,
            CustomerPaperCode = first.CustomerPaperCode,
            Collected = all.Sum(r => r.Collected), Fee = all.Sum(r => r.Fee),
            Revenue = all.Sum(r => r.Revenue), Quantity = rows.Sum(r => r.Quantity),
            MeterUnits = rows.Sum(r => r.MeterUnits),
            DeviceName = string.Join(" • ", rows.Select(r => r.DeviceName)
                .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct()),
            EmployeeName = first.EmployeeName, EmployeeId = first.EmployeeId,
            ItemName = first.ItemName, ItemId = first.ItemId,
            UnitPrice = first.UnitPrice,
            ComplaintEmployeeName = first.ComplaintEmployeeName,
            ComplaintEmployeeId = first.ComplaintEmployeeId,
            BookingLineId = first.BookingLineId, BookingId = first.BookingId,
            PaymentStatus = first.PaymentStatus, DueAmount = first.DueAmount,
            PurchaseDate = first.PurchaseDate,
            AuditKey = $"group:{first.BookingId}:{first.ItemId}:{first.EmployeeId}",
        };
        var sources = all.Select(r => r.Source).Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct().ToList();
        merged.Source = string.Join(" + ", sources);
        // طرق الدفع: خزينة واحدة تظهر كما هي، وأكثر من طريقة تحت مبلغ التحصيل.
        var treasuries = all.Where(r => r.Collected != 0
                && !string.IsNullOrWhiteSpace(r.TreasuryName))
            .GroupBy(r => r.TreasuryName!)
            .Select(g => (Name: g.Key, Code: g.First().TreasuryCode,
                Type: g.First().TreasuryType, Amount: g.Sum(r => r.Collected)))
            .ToList();
        if (treasuries.Count == 1)
        {
            merged.TreasuryName = treasuries[0].Name;
            merged.TreasuryCode = treasuries[0].Code;
            merged.TreasuryType = treasuries[0].Type;
        }
        else if (treasuries.Count > 1)
        {
            merged.TreasuryBreakdown = string.Join(" • ",
                treasuries.Select(t => $"{t.Name}: {t.Amount:N2}"));
        }
        return merged;
    }
}
