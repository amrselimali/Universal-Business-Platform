using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// شاشة «تسويات المرتبات» (0303): تسوية على بند مرتبات باختيار الموظف بالاسم مع
/// الكود من قائمة بحث (لا كتابة كود يدوياً)، والبند إلزامي لأنه يحدد نوع التسوية
/// وسطرها في الكشف، والسبب إلزامي. تبويب ثانٍ سجل بكل التسويات بحالاتها وفلاتر
/// الموظف/البند/الحالة/الفترة، مع تعديل وحذف المسودة واعتمادها، وإلغاء المعتمد
/// قبل حسابه. المحسوبة تحمل رقم دورتها فلا تدخل دورة أخرى.
/// </summary>
public partial class Adjustments
{
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<PayrollItem> _items = Array.Empty<PayrollItem>();
	private IReadOnlyList<PayrollAdjustment> _rows = Array.Empty<PayrollAdjustment>();
	private int _activeTab;
	private PayrollAdjustment? _auditFor;
	private IReadOnlyList<PayrollAdjustmentAuditRow> _auditRows =
		Array.Empty<PayrollAdjustmentAuditRow>();

	// -- نموذج التسوية --
	private Guid? _editingId;
	private Employee? _employee;
	private Guid? _itemId;
	private decimal? _amount;
	private DateTime? _date;
	private bool _taxable;
	private bool _insurable;
	private string _reason = "";
	private bool _saving;

	// -- فلاتر السجل --
	private Employee? _filterEmployee;
	private Guid? _filterItemId;
	private string _filterStatus = "";
	private DateTime? _filterFrom;
	private DateTime? _filterTo;

	protected override string ScreenCode => ScreenCodes.PayrollAdjustments;

	protected override async Task OnLoadAsync()
	{
		// اليوم بتوقيت إعدادات العرض لا توقيت السيرفر.
		var today = Fmt.Today;
		_date = today;
		_filterFrom = new DateTime(today.Year, today.Month, 1);
		_filterTo = today;
		_employees = await EmployeeOptions.ListActiveOptionsAsync(Array.Empty<Guid>(), true,
			includeSeniorManagement: Actor?.CanViewSeniorManagement ?? false);
		_items = await PayrollConfiguration.ListItemsAsync(includeInactive: true);
		await LoadRowsAsync();
	}

	private async Task LoadRowsAsync()
	{
		var filter = new PayrollAdjustmentFilter
		{
			EmployeeId = _filterEmployee?.Id,
			PayrollItemId = _filterItemId,
			Status = string.IsNullOrWhiteSpace(_filterStatus) ? null : _filterStatus,
			From = _filterFrom is { } from ? DateOnly.FromDateTime(from) : null,
			To = _filterTo is { } to ? DateOnly.FromDateTime(to) : null
		};
		_rows = await AdjustmentService.ListAsync(filter);
	}

	// -- الفلاتر تعيد التحميل فور تغييرها (كانت بلا أي معالج فلا تعمل) --
	private async Task OnFilterEmployeeChanged(Employee? value)
	{
		_filterEmployee = value;
		await LoadRowsAsync();
	}

	private async Task OnFilterItemChanged(Guid? value)
	{
		_filterItemId = value;
		await LoadRowsAsync();
	}

	private async Task OnFilterStatusChanged(string value)
	{
		_filterStatus = value ?? "";
		await LoadRowsAsync();
	}

	private async Task OnFilterFromChanged(DateTime? value)
	{
		_filterFrom = value;
		await LoadRowsAsync();
	}

	private async Task OnFilterToChanged(DateTime? value)
	{
		_filterTo = value;
		await LoadRowsAsync();
	}

	// -- البحث والاختيار: الموظف يُعرض ويُختار بالكود والاسم والفرع معاً --
	private Task<IEnumerable<Employee>> SearchEmployees(string value, CancellationToken ct)
	{
		IEnumerable<Employee> source = _employees.OrderBy(x => x.Code);
		if (!string.IsNullOrWhiteSpace(value))
		{
			var text = value.Trim();
			source = source.Where(x =>
				x.Code.Contains(text, StringComparison.OrdinalIgnoreCase)
				|| x.NameAr.Contains(text, StringComparison.OrdinalIgnoreCase)
				|| (x.BranchName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false));
		}
		return Task.FromResult(source.Take(30));
	}

	// الفرع مع الكود والاسم: الأكواد تتكرر بين الفروع فالفرع هو الفارق.
	private static string? EmployeeLabel(Employee? employee) =>
		employee is null ? null
		: string.IsNullOrWhiteSpace(employee.BranchName)
			? $"{employee.Code} — {employee.NameAr}"
			: $"{employee.Code} — {employee.NameAr} ({employee.BranchName})";

	private static string ItemLabel(PayrollItem item) => $"{item.Code} — {item.NameAr}";

	private static string EmployeeText(PayrollAdjustment row) =>
		string.IsNullOrWhiteSpace(row.EmployeeCode)
			? row.EmployeeId.ToString()
			: $"{row.EmployeeCode} — {row.EmployeeNameAr}";

	private string RunText(PayrollAdjustment row) =>
		row.RunSalaryFrom is { } from && row.RunSalaryTo is { } to
			? $"{Fmt.DateOnly(from)} – {Fmt.DateOnly(to)}"
			: row.CalculatedInRunId is null ? "—" : "محسوبة";

	private static string AuditActionLabel(string? action) => action?.ToLowerInvariant() switch
	{
		PayrollAdjustmentAuditActions.Created => "إنشاء",
		PayrollAdjustmentAuditActions.Updated => "تعديل",
		PayrollAdjustmentAuditActions.Approved => "اعتماد",
		PayrollAdjustmentAuditActions.Cancelled => "إلغاء",
		PayrollAdjustmentAuditActions.Calculated => "حساب في دورة",
		PayrollAdjustmentAuditActions.Deleted => "حذف",
		PayrollAdjustmentAuditActions.ReturnedToDraft => "رجوع مسودة بعد إلغاء الدورة",
		_ => action ?? ""
	};

	private static string ItemText(PayrollAdjustment row) =>
		row.PayrollItemId is null ? "—" : $"{row.ItemCode} — {row.ItemNameAr}";

	private static string StatusLabel(string? status) => status?.ToLowerInvariant() switch
	{
		PayrollAdjustmentStatuses.Draft => "مسودة",
		PayrollAdjustmentStatuses.Approved => "معتمدة",
		PayrollAdjustmentStatuses.Calculated => "محسوبة",
		PayrollAdjustmentStatuses.Cancelled => "ملغاة",
		_ => status ?? ""
	};

	private static Color StatusColor(string? status) => status?.ToLowerInvariant() switch
	{
		PayrollAdjustmentStatuses.Draft => Color.Default,
		PayrollAdjustmentStatuses.Approved => Color.Success,
		PayrollAdjustmentStatuses.Calculated => Color.Info,
		PayrollAdjustmentStatuses.Cancelled => Color.Error,
		_ => Color.Default
	};

	// -- الحفظ (إنشاء أو تعديل مسودة) --
	private async Task SaveAsync()
	{
		if (!EnsureCanWrite() || _saving) return;
		if (_employee is null)
		{
			ShowError(new ValidationAppException("validation.payroll_adjustment_employee_required"));
			return;
		}
		var draft = new PayrollAdjustment
		{
			Id = _editingId ?? Guid.NewGuid(),
			EmployeeId = _employee.Id,
			EmployeeCode = _employee.Code,
			EmployeeNameAr = _employee.NameAr,
			PayrollItemId = _itemId,
			Amount = _amount ?? 0m,
			EffectiveDate = _date is { } date ? DateOnly.FromDateTime(date) : default,
			IsTaxable = _taxable,
			IsInsurable = _insurable,
			Reason = _reason?.Trim() ?? ""
		};
		_saving = true;
		try
		{
			if (_editingId is null)
			{
				await AdjustmentService.CreateAsync(draft, Actor!);
				Snackbar.Add("تم حفظ التسوية كمسودة.", Severity.Success);
			}
			else
			{
				await AdjustmentService.UpdateAsync(draft, Actor!);
				Snackbar.Add("تم تعديل المسودة.", Severity.Success);
			}
			var wasEditing = _editingId is not null;
			ResetForm();
			await LoadRowsAsync();
			// بعد حفظ تعديل يرجع للسجل ليرى الصف المعدَّل؛ الإنشاء يبقى في النموذج.
			if (wasEditing) _activeTab = 1;
		}
		catch (AppException ex) { ShowError(ex); }
		finally { _saving = false; }
	}

	private void Edit(PayrollAdjustment row)
	{
		_editingId = row.Id;
		// موظف لم يعد نشطاً لا يوجد في قائمة البحث: يُبنى من بيانات الصف نفسه
		// حتى لا يظهر النموذج بلا موظف فيظن المستخدم أن التعديل لم يعمل.
		_employee = _employees.FirstOrDefault(x => x.Id == row.EmployeeId)
			?? new Employee
			{
				Id = row.EmployeeId, Code = row.EmployeeCode ?? "",
				NameAr = row.EmployeeNameAr ?? "", BranchName = row.EmployeeBranchName
			};
		_itemId = row.PayrollItemId;
		_amount = row.Amount;
		_date = row.EffectiveDate.ToDateTime(TimeOnly.MinValue);
		_taxable = row.IsTaxable;
		_insurable = row.IsInsurable;
		_reason = row.Reason;
		// التبديل لتبويب النموذج: بلا هذا يُملأ النموذج خلف السجل فلا يرى شيئاً.
		_activeTab = 0;
	}

	private void ResetForm()
	{
		_editingId = null;
		_employee = null;
		_itemId = null;
		_amount = null;
		_date = Fmt.Today;
		_taxable = false;
		_insurable = false;
		_reason = "";
	}

	private async Task DeleteAsync(PayrollAdjustment row)
	{
		if (!Can(ActionCodes.Delete)) { ShowError(new ForbiddenException()); return; }
		var kind = PayrollAdjustmentStatuses.IsCancelled(row.Status) ? "الملغاة" : "مسودة";
		if (!await ConfirmAsync($"حذف تسوية {kind} {row.Amount:N2} — {EmployeeText(row)}؟")) return;
		await RunAsync(async () =>
		{
			if (await AdjustmentService.DeleteAsync(row.Id, Actor!))
				Snackbar.Add("تم حذف التسوية.", Severity.Success);
			if (_auditFor?.Id == row.Id) _auditFor = null;
			if (_editingId == row.Id) ResetForm();
			await LoadRowsAsync();
		});
	}

	private async Task ApproveAsync(PayrollAdjustment row)
	{
		if (!await ConfirmAsync($"اعتماد التسوية {row.Amount:N2} — {EmployeeText(row)}؟")) return;
		await RunAsync(async () =>
		{
			if (await AdjustmentService.ApproveAsync(row.Id, Actor!))
				Snackbar.Add("تم اعتماد التسوية — تدخل الدورة القادمة التي تغطي تاريخها.", Severity.Success);
			await LoadRowsAsync();
		});
	}

	private async Task CancelAsync(PayrollAdjustment row)
	{
		if (!await ConfirmAsync($"إلغاء التسوية المعتمدة {row.Amount:N2} — {EmployeeText(row)}؟")) return;
		await RunAsync(async () =>
		{
			if (await AdjustmentService.CancelAsync(row.Id, Actor!))
				Snackbar.Add("تم إلغاء التسوية.", Severity.Success);
			await LoadRowsAsync();
		});
	}

	private async Task ShowAuditAsync(PayrollAdjustment row)
	{
		await RunAsync(async () =>
		{
			_auditRows = await AdjustmentService.AuditAsync(row.Id, Actor!);
			_auditFor = row;
		});
	}

	private async Task<bool> ConfirmAsync(string message)
	{
		var result = await Dialogs.ShowMessageBoxAsync("تأكيد", message, yesText: "نعم", cancelText: "لا");
		return result == true;
	}
}
