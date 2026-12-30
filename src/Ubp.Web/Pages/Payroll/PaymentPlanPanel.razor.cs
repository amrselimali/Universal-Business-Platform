using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// لوحة خطة تقسيم سداد الدورة داخل شاشة الدورات (0288): سطور موظف/طريقة/
/// مبلغ/عمولة تحويل، وإجمالياتها، وتفصيل فئات النقدية للمبلغ النقدي.
/// </summary>
public partial class PaymentPlanPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public ActorContext? Actor { get; set; }
	[Parameter] public bool CanEdit { get; set; }
	[Parameter] public Guid RunId { get; set; }
	[Parameter] public IReadOnlyList<PayrollResult> Results { get; set; } =
		Array.Empty<PayrollResult>();
	[Parameter] public IReadOnlyList<TreasuryMethod> Methods { get; set; } =
		Array.Empty<TreasuryMethod>();

	private IReadOnlyList<PayrollPaymentPlanLine> _lines =
		Array.Empty<PayrollPaymentPlanLine>();
	private IReadOnlyList<PayrollCashBreakdownLine> _breakdown =
		Array.Empty<PayrollCashBreakdownLine>();
	private decimal _remainder;
	private Guid? _employeeId;
	private Guid? _methodId;
	private decimal _amount;
	private decimal _fee;
	private string? _accountReference;
	private Guid? _editingId;
	private bool _busy;
	private Guid _loadedRunId;

	private decimal CashTotal => _lines
		.Where(line => Methods.Any(m => IsLineMethod(line, m)
			&& string.Equals(m.MethodType, PaymentMethodTypes.Cash,
				StringComparison.OrdinalIgnoreCase)))
		.Sum(line => line.Amount);

	/// <summary>مطابقة السطر بالطريقة بالمعرّف أولاً (0314)، وبالكود للصفوف القديمة.</summary>
	private static bool IsLineMethod(PayrollPaymentPlanLine line, TreasuryMethod method) =>
		line.TreasuryMethodId is { } id ? method.Id == id : method.Code == line.MethodCode;

	protected override async Task OnParametersSetAsync()
	{
		if (_loadedRunId == RunId) return;
		_loadedRunId = RunId;
		await LoadAsync();
	}

	private async Task LoadAsync()
	{
		_lines = await Plans.ListAsync(RunId);
		var denominations = await Validation.ListDenominationsAsync();
		(_breakdown, _remainder) = PayrollCashBreakdown.Compute(CashTotal, denominations);
	}

	private string MethodLabel(PayrollPaymentPlanLine line) =>
		Methods.FirstOrDefault(m => IsLineMethod(line, m)) is { } method
			? $"{method.NameAr} — {method.TreasuryName}"
			: line.MethodCode;

	private async Task AddAsync()
	{
		if (Actor is null || _employeeId is not { } employeeId) return;
		_busy = true;
		try
		{
			if (_methodId is not { } methodId) return;
			var method = Methods.FirstOrDefault(m => m.Id == methodId);
			// التعديل المباشر استثناء لهذه الدورة فقط: نفس معرّف السطر،
			// وإعدادات سداد ملف الموظف لا تُمسّ فتعود طريقته الشهر التالي.
			await Plans.SaveAsync(new PayrollPaymentPlanLine
			{
				Id = _editingId ?? Guid.Empty,
				PayrollRunId = RunId, EmployeeId = employeeId,
				TreasuryMethodId = methodId, MethodCode = method?.Code ?? "",
				Amount = _amount, TransferFee = _fee,
				AccountReference = _accountReference
			}, Actor);
			_amount = 0;
			_fee = 0;
			_accountReference = null;
			_editingId = null;
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private void Edit(PayrollPaymentPlanLine line)
	{
		_editingId = line.Id;
		_employeeId = line.EmployeeId;
		_methodId = Methods.FirstOrDefault(m => IsLineMethod(line, m))?.Id
			?? line.TreasuryMethodId;
		_amount = line.Amount;
		_fee = line.TransferFee;
		_accountReference = line.AccountReference;
	}

	private async Task DeleteAsync(PayrollPaymentPlanLine line)
	{
		if (Actor is null) return;
		try
		{
			await Plans.DeleteAsync(line.Id, Actor);
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	/// <summary>
	/// «تعبئة من إعدادات السداد» (0309): يقرأ إعدادات السداد السارية لكل موظف ويولّد سطور
	/// خطته بعمولة صفر. من لا تطابق إعداداته صافيه لا يُعبَّأ ويُعرض فرقه — لا توزيع آلي.
	/// </summary>
	private async Task AutoFillAsync()
	{
		if (Actor is null || _busy) return;
		_busy = true;
		try
		{
			var result = await Plans.AutoFillAsync(Actor, RunId);
			await LoadAsync();
			var message = string.Format(T.T("payroll.validation.plan_autofill_result"),
				result.FilledEmployees, result.LinesAdded, result.SkippedNoSettings,
				result.SkippedAlreadyPlanned);
			if (result.Mismatches.Count == 0)
				Snackbar.Add(message, Severity.Success);
			else
				Snackbar.Add(message + " · " + string.Join("، ", result.Mismatches.Select(m =>
					$"{m.EmployeeCode} — {m.EmployeeName}: {m.Difference:N2}")), Severity.Warning);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}
}
