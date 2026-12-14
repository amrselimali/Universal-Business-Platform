using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// قسم «الحضور المعياري لكل فرع» داخل شاشة إعدادات الحضور (0286): وقت وصول
/// معياري اختياري لكل فرع لحساب التأخير بوقت الوصول عند تفعيله في الوردية.
/// </summary>
public partial class AttendanceBranchStandardPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	/// <summary>الفاعل من الصفحة الحاضنة — الحفظ عملية مسجَّلة بصلاحية الشاشة.</summary>
	[Parameter] public ActorContext? Actor { get; set; }

	private IReadOnlyList<BranchAttendanceStandard> _standards =
		Array.Empty<BranchAttendanceStandard>();
	private bool _busy;

	protected override async Task OnInitializedAsync()
	{
		try { _standards = await Shifts.ListBranchStandardsAsync(); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task SaveAsync(BranchAttendanceStandard standard)
	{
		if (Actor is null) return;
		_busy = true;
		try
		{
			await Shifts.SaveBranchStandardAsync(standard.BranchId,
				string.IsNullOrWhiteSpace(standard.StandardArrivalTime)
					? null : standard.StandardArrivalTime.Trim(), Actor);
			Snackbar.Add($"تم حفظ الحضور المعياري لفرع {standard.BranchName}.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
