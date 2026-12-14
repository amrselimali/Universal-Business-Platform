using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// شاشة عمولات التنفيذ وأجر الجلسة (0287): إعدادات المحرك وقواعد الأصناف
/// واستثناءات الموظفين وقائمتا المعلّقات وأنواع صرف الموظف — كل لوحة
/// تحمل بياناتها، والشاشة تجلب قوائم الاختيار المشتركة فقط.
/// </summary>
public partial class Commissions
{
	private IReadOnlyList<PayrollItem> _payrollItems = Array.Empty<PayrollItem>();
	private IReadOnlyList<ItemOption> _items = Array.Empty<ItemOption>();
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<Account> _accounts = Array.Empty<Account>();

	protected override string ScreenCode => ScreenCodes.PayrollCommissions;

	protected override async Task OnLoadAsync()
	{
		_payrollItems = (await PayrollConfiguration.ListItemsAsync(true))
			.Where(x => !PayrollSystemItemCodes.IsSystemItem(x.Code)).ToList();
		_items = await Lookup.ItemsAsync(Actor!, null, take: 500);
		_employees = await MasterData.EmployeeBranchOptionsAsync(Actor!, null);
		_accounts = await Lookup.PostableAccountsAsync(Actor!);
	}
}
