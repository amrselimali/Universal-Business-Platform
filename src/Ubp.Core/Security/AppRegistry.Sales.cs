using static Ubp.Core.Security.ScreenCodes;
using static Ubp.Core.Security.ActionCodes;

namespace Ubp.Core.Security;

/// <summary>شاشات المبيعات الإضافية (مفصولة للحفاظ على سقف 300 سطر للملف).</summary>
public static partial class AppRegistry
{
    private static ScreenAction SA(string code) => new(code, $"action.{code.ToLowerInvariant()}");

    // خاصية (لا حقل) حتى لا يعتمد ترتيب التهيئة الساكنة على ترتيب الملفات.
    private static IReadOnlyList<ScreenDefinition> SalesExtraScreens => new List<ScreenDefinition>
    {
        new(Reservations, "/sales/reservations", "BookmarkAdded", "screen.reservations", GroupSales,
            new[] { SA(View), SA(Execute), SA(EditExecuted), SA(ReleaseReservation),
                    SA(ExtendReservation), SA(SettleAccount), SA(AdjustPrice),
                    // ملحق جلسة منفذة — صلاحية مستقلة لا تُمنح لأي دور تلقائيًا — 0374.
                    SA(SessionSupplement),
                    // استخدام/استرداد دفعة مقدمة غير مخصصة من تسوية العميلة — 0361.
                    SA(UnallocatedAdvanceUse), SA(UnallocatedAdvanceRefund),
                    SA(ExportCsv),
                    SA(Print) }),


        // نقطة البيع وإيصالاتها (نُقلت هنا للحفاظ على سقف 300 سطر في AppRegistry.cs).
        new(PosTerminal, "/pos/terminal", "PointOfSale", "screen.pos_terminal", GroupSales,
            new[] { SA(View), SA(Checkout), SA(Collect), SA(SendWhatsApp), SA(SaveDraft),
                    SA(CompleteCollection), SA(TransferService),
                    // تحميل على موظف/حساب من حوار تحصيل الخدمات المحجوزة وحده.
                    SA(ChargeToEmployee), SA(ChargeToAccount),
                    // تسجيل جلسات الموظفين وحده، بلا إتمام بيع للعملاء — 0352.
                    SA(EmployeeSessions),
                    // إيداع دفعة مقدمة غير مخصصة وحده — 0358.
                    SA(UnallocatedAdvanceDeposit), SA(UnallocatedAdvanceUse) }, "pos.terminal"),

        new(PosReceipts, "/pos/receipts", "ReceiptLong", "screen.pos_receipts", GroupSales,
            new[] { SA(View), SA(Print), SA(EditReceipt), SA(Delete) }, "pos.receipts")
    };
}
