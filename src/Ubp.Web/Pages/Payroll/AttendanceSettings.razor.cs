using Microsoft.AspNetCore.Components;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// شاشة «إعدادات الحضور» — تجمع ما كان في شاشة «أجهزة الحضور والبصمة»
/// (الماكينات + إعدادات المزامنة عبر الإنترنت) مع سياسات الحضور والانصراف
/// وقاعدة خصم الغياب والإضافي المنقولة من شاشة الحضور والانصراف.
/// الصلاحية نفسها المحفوظة (PayrollAttendanceDevices) فلا تفقد أي دور منحه القائم.
/// </summary>
public partial class AttendanceSettings
{
	protected override string ScreenCode => ScreenCodes.PayrollAttendanceDevices;

	/// <summary>لا تحميل على مستوى الصفحة: كل قسم يحمّل بياناته داخل مكوّنه.</summary>
	protected override Task OnLoadAsync() => Task.CompletedTask;
}
