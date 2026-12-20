using MudBlazor;
using MudBlazor.Utilities.Exceptions;
using Ubp.Core;

namespace Ubp.Web.Services;

/// <summary>
/// محوّل تاريخ لمنتقي التاريخ القابل للكتابة: يعرض سنة-شهر-يوم، ويقبل
/// عند الكتابة الصيغ الشائعة (01/01/2025 و1/1/2025 و2025-01-01)
/// بصرف النظر عن ثقافة خادم التشغيل. الصيغة الخاطئة ترمي خطأ تحويل
/// بمفتاح مترجم (Converter_InvalidDateTime) فيظهر بالعربية لا بالإنجليزية.
/// </summary>
public sealed class FlexibleDateConverter : IReversibleConverter<DateTime?, string>
{
    public static readonly FlexibleDateConverter Instance = new();

    public string Convert(DateTime? value) => FlexibleDate.Format(value) ?? "";

    public DateTime? ConvertBack(string text)
    {
        if (FlexibleDate.TryParse(text, out var value)) return value;
        throw new ConversionException("Converter_InvalidDateTime");
    }
}
