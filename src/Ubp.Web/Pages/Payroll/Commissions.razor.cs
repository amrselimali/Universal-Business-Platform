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
	private IReadOnlyList<ItemCategory> _categories = Array.Empty<ItemCategory>();
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<Account> _accounts = Array.Empty<Account>();
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();

	protected override string ScreenCode => ScreenCodes.PayrollCommissions;

	protected override async Task OnLoadAsync()
	{
		_payrollItems = (await PayrollConfiguration.ListItemsAsync(true))
			.Where(x => !PayrollSystemItemCodes.IsSystemItem(x.Code)).ToList();
		_items = await Lookup.CommissionItemsAsync(Actor!, null, take: 500);
		_categories = await Lookup.ItemCategoriesAsync(Actor!);
		_employees = await MasterData.EmployeeBranchOptionsAsync(Actor!, null);
		_accounts = await Lookup.PostableAccountsAsync(Actor!);
		_branches = await BranchService.OptionsAsync(Actor!);
	}
}
