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
	private string _methodCode = "";
	private decimal _amount;
	private decimal _fee;
	private bool _busy;
	private Guid _loadedRunId;

	private decimal CashTotal => _lines
		.Where(line => Methods.Any(m => m.Code == line.MethodCode
			&& string.Equals(m.MethodType, PaymentMethodTypes.Cash,
				StringComparison.OrdinalIgnoreCase)))
		.Sum(line => line.Amount);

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

	private string MethodLabel(string code) =>
		Methods.FirstOrDefault(m => m.Code == code) is { } method
			? $"{method.NameAr} — {method.TreasuryName}"
			: code;

	private async Task AddAsync()
	{
		if (Actor is null || _employeeId is not { } employeeId) return;
		_busy = true;
		try
		{
			await Plans.SaveAsync(new PayrollPaymentPlanLine
			{
				PayrollRunId = RunId, EmployeeId = employeeId,
				MethodCode = _methodCode, Amount = _amount, TransferFee = _fee
			}, Actor);
			_amount = 0;
			_fee = 0;
			await LoadAsync();
			Snackbar.Add(T.T("common.saved"), Severity.Success);
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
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
