using MudBlazor;

namespace Ubp.Web.Components.Shared;

/// <summary>
/// أيقونة كل شاشة في القائمة الجانبية (وفي الرئيسية وصلاحيات الأدوار).
/// كل مفاتيح AppRegistry (65) مربوطة هنا، فمفيش شاشة تقع على أيقونة الدائرة.
/// </summary>
public static class AppIcons
{
    public static string Resolve(string key) => key switch
    {
        "AccessTime" => Icons.Material.Filled.AccessTime,
        "AccountBalance" => Icons.Material.Filled.AccountBalance,
        "AccountBalanceWallet" => Icons.Material.Filled.AccountBalanceWallet,
        "AccountTree" => Icons.Material.Filled.AccountTree,
        "AdminPanelSettings" => Icons.Material.Filled.AdminPanelSettings,
        "Assessment" => Icons.Material.Filled.Assessment,
        "AssignmentReturn" => Icons.Material.Filled.AssignmentReturn,
        "Badge" => Icons.Material.Filled.Badge,
        "Balance" => Icons.Material.Filled.Balance,
        "BookmarkAdded" => Icons.Material.Filled.BookmarkAdded,
        "Build" => Icons.Material.Filled.Build,
        "Calculate" => Icons.Material.Filled.Calculate,
        "CalendarMonth" => Icons.Material.Filled.CalendarMonth,
        "CallSplit" => Icons.Material.Filled.CallSplit,
        "Category" => Icons.Material.Filled.Category,
        "CompareArrows" => Icons.Material.Filled.CompareArrows,
        "Contacts" => Icons.Material.Filled.Contacts,
        "Dashboard" => Icons.Material.Filled.SpaceDashboard,
        "Description" => Icons.Material.Filled.Description,
        "DonutLarge" => Icons.Material.Filled.DonutLarge,
        "EditNote" => Icons.Material.Filled.EditNote,
        "Event" => Icons.Material.Filled.Event,
        "EventAvailable" => Icons.Material.Filled.EventAvailable,
        "EventBusy" => Icons.Material.Filled.EventBusy,
        "EventNote" => Icons.Material.Filled.EventNote,
        "FactCheck" => Icons.Material.Filled.FactCheck,
        // علامة فيس بوك الزرقاء المميزة: حرف f أبيض على دائرة زرقاء (#1877F2)،
        // بألوان صريحة فلا تتلون بلون أيقونات القائمة ولا بلون الحالة النشطة.
        "Facebook" => FacebookIcon,
        "FormatListNumbered" => Icons.Material.Filled.FormatListNumbered,
        "Functions" => Icons.Material.Filled.Functions,
        "Groups" => Icons.Material.Filled.Groups,
        "Handshake" => Icons.Material.Filled.Handshake,
        "HealthAndSafety" => Icons.Material.Filled.HealthAndSafety,
        "History" => Icons.Material.Filled.History,
        "HourglassBottom" => Icons.Material.Filled.HourglassBottom,
        "Hub" => Icons.Material.Filled.Hub,
        "Inventory" => Icons.Material.Filled.Inventory,
        "Inventory2" => Icons.Material.Filled.Inventory2,
        "LocalShipping" => Icons.Material.Filled.LocalShipping,
        "ManageAccounts" => Icons.Material.Filled.ManageAccounts,
        "MenuBook" => Icons.Material.Filled.MenuBook,
        "MonitorHeart" => Icons.Material.Filled.MonitorHeart,
        "Notifications" => Icons.Material.Filled.Notifications,
        "NotificationsActive" => Icons.Material.Filled.NotificationsActive,
        "Paid" => Icons.Material.Filled.Paid,
        "People" => Icons.Material.Filled.People,
        "Percent" => Icons.Material.Filled.Percent,
        "PhoneAndroid" => Icons.Material.Filled.PhoneAndroid,
        "PlaylistAdd" => Icons.Material.Filled.PlaylistAdd,
        "PointOfSale" => Icons.Material.Filled.PointOfSale,
        "QueryStats" => Icons.Material.Filled.QueryStats,
        "Receipt" => Icons.Material.Filled.Receipt,
        "ReceiptLong" => Icons.Material.Filled.ReceiptLong,
        "RequestQuote" => Icons.Material.Filled.RequestQuote,
        "Schedule" => Icons.Material.Filled.Schedule,
        "Schema" => Icons.Material.Filled.Schema,
        "Science" => Icons.Material.Filled.Science,
        "Sell" => Icons.Material.Filled.Sell,
        "Settings" => Icons.Material.Filled.Tune,
        "Shield" => Icons.Material.Filled.Shield,
        "Storage" => Icons.Material.Filled.Storage,
        "Straighten" => Icons.Material.Filled.Straighten,
        "SwapHoriz" => Icons.Material.Filled.SwapHoriz,
        "TrendingDown" => Icons.Material.Filled.TrendingDown,
        "Tune" => Icons.Material.Filled.DynamicForm,
        "UploadFile" => Icons.Material.Filled.UploadFile,
        "Warehouse" => Icons.Material.Filled.Warehouse,
        _ => Icons.Material.Filled.Circle
    };

    /// <summary>
    /// أيقونة فيس بوك مرسومة SVG داخل المشروع (مكتبة الأيقونات لا تحمل
    /// النسخة الملونة): دائرة زرقاء وحرف f أبيض، بنفس إطار 24×24 كباقي
    /// أيقونات القائمة فتتساوى معها حجمًا ومحاذاة.
    /// </summary>
    private const string FacebookIcon =
        "<circle cx=\"12\" cy=\"12\" r=\"10\" fill=\"#1877F2\"/>" +
        "<path fill=\"#FFFFFF\" transform=\"translate(7.6 5.2) scale(0.0275)\" " +
        "d=\"M279.14 288l14.22-92.66h-88.91v-60.13c0-25.35 12.42-50.06 " +
        "52.24-50.06h40.42V6.26S260.43 0 225.36 0c-73.22 0-121.08 44.38" +
        "-121.08 124.72v70.62H22.89V288h81.39v224h100.17V288z\"/>";
}
