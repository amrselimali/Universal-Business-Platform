using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// قسم «حالات البصمة الناقصة» داخل شاشة الحضور والانصراف (0286): قائمة قبل
/// الحساب للاعتماد أو التعديل — الاقتراح بساعات الموظف القياسية واتجاه من وقت
/// البصمة ونمطه، ومن لا ساعات قياسية له يدخل وقتاً فعلياً. الفترة والفرع من
/// فلترة الشاشة الحاضنة.
/// </summary>
public partial class AttendanceIncompletePanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public DateOnly From { get; set; }
	[Parameter] public DateOnly To { get; set; }
	[Parameter] public Guid? BranchId { get; set; }
	[Parameter] public EventCallback OnApproved { get; set; }

	private IReadOnlyList<PayrollIncompletePunchCase> _cases =
		Array.Empty<PayrollIncompletePunchCase>();
	private bool _busy;
	private bool _loaded;

	private sealed class EditTimes
	{
		public string CheckIn { get; set; } = "";
		public string CheckOut { get; set; } = "";
	}

	private readonly Dictionary<Guid, EditTimes> _editTimes = new();

	private EditTimes Edits(PayrollIncompletePunchCase punchCase)
	{
		if (!_editTimes.TryGetValue(punchCase.AttendanceId, out var edits))
		{
			edits = new EditTimes
			{
				CheckIn = (punchCase.SuggestedCheckIn ?? punchCase.CheckIn)?.ToString("HH:mm") ?? "",
				CheckOut = (punchCase.SuggestedCheckOut ?? punchCase.CheckOut)?.ToString("HH:mm") ?? ""
			};
			_editTimes[punchCase.AttendanceId] = edits;
		}
		return edits;
	}

	private async Task LoadAsync()
	{
		_busy = true;
		try
		{
			_cases = await Shifts.ListIncompleteCasesAsync(From, To, BranchId);
			_editTimes.Clear();
			_loaded = true;
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private async Task ApproveAsync(PayrollIncompletePunchCase punchCase)
	{
		if (Actor is null) return;
		var edits = Edits(punchCase);
		if (!TimeOnly.TryParse(edits.CheckIn.Trim(), out var checkIn)
			|| !TimeOnly.TryParse(edits.CheckOut.Trim(), out var checkOut))
		{
			Snackbar.Add("أدخل وقت الدخول ووقت الخروج بصيغة HH:mm — بلا وقت فعلي لا اعتماد.",
				Severity.Warning);
			return;
		}
		_busy = true;
		try
		{
			await Shifts.ApproveCompletionAsync(punchCase.EmployeeId, punchCase.WorkDate,
				checkIn, checkOut, Actor);
			Snackbar.Add("تم اعتماد استكمال البصمة وحفظ اليومية.", Severity.Success);
			await LoadAsync();
			await OnApproved.InvokeAsync();
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private static string ExistingPunch(PayrollIncompletePunchCase punchCase) =>
		punchCase.CheckIn is { } checkIn ? $"دخول {checkIn:HH:mm}"
		: punchCase.CheckOut is { } checkOut ? $"خروج {checkOut:HH:mm}" : "—";

	private static string DirectionLabel(PayrollIncompletePunchCase punchCase)
	{
		if (!punchCase.CompletionEnabled) return "الاستكمال غير مفعّل في الوردية";
		if (punchCase.StandardHours <= 0) return "لا ساعات قياسية";
		return punchCase.SuggestedDirection switch
		{
			PayrollIncompletePunch.DirectionIn => "دخول",
			PayrollIncompletePunch.DirectionOut => "خروج",
			_ => "—"
		};
	}
}
