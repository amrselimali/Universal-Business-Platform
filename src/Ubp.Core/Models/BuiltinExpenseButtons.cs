namespace Ubp.Core.Models;

/// <summary>
/// تعريف أزرار شاشة مصروفات تشغيلية الحالية في الإعدادات (0338): كل زر
/// له إظهار في الشاشة واسم مخصص يظهر فيها فقط، ولكل خلية من خلاياه
/// تعليم إظهار للكل أو غير معلّمة بقيمة افتراضية تظهر فقط لصاحب صلاحية
/// إظهار الافتراضيات، واسم عرض مخصص في سطر التسجيل فقط. بلا تعريف محفوظ
/// الأسماء والخلايا الحالية كما هي حتى لا يتغير شيء عند التحديث.
/// </summary>
public sealed class BuiltinButtonDefinition
{
    public string ButtonKey { get; set; } = "";
    public bool ShowInScreen { get; set; } = true;
    public string? CustomName { get; set; }
    /// <summary>ترتيب الظهور بين كل أزرار الشاشة، حالية ومخصصة (0341).</summary>
    public int SortOrder { get; set; }
    public List<BuiltinButtonCell> Cells { get; set; } = new();
    public BuiltinButtonCell Cell(string key) =>
        Cells.FirstOrDefault(c => c.CellKey == key)
        ?? new BuiltinButtonCell { ButtonKey = ButtonKey, CellKey = key };
}

public sealed class BuiltinButtonCell
{
    public string ButtonKey { get; set; } = "";
    public string CellKey { get; set; } = "";
    public bool Show { get; set; } = true;
    /// <summary>القيمة الافتراضية نصاً: رقم أو تاريخ أو معرف أو اختيار.</summary>
    public string? DefaultValue { get; set; }
    public string? Label { get; set; }
    /// <summary>صاحب صلاحية إظهار الافتراضيات يرى الخلية غير المعلّمة.</summary>
    public bool CanShowDefaults { get; set; }
    public bool Visible => Show || CanShowDefaults;
}

public sealed record BuiltinCellCatalog(string Key, string LabelKey, string Kind);

public static class BuiltinExpenseButtons
{
    public const string Expense = "expense";
    public const string CashHandover = "cash_handover";
    public const string EmployeeAdvance = "employee_advance";
    public const string ItemTransfer = "item_transfer";
    public const string PurchaseReturn = "purchase_return";
    public const string DeferredPayment = "deferred_payment";
    public const string TreasuryTransfer = "treasury_transfer";
    public const string EmployeeDeduction = "employee_deduction";

    public static readonly string[] Keys =
        { Expense, CashHandover, EmployeeAdvance, ItemTransfer, PurchaseReturn,
          DeferredPayment, TreasuryTransfer, EmployeeDeduction };

    /// <summary>الترتيب الحالي افتراضياً: الحالية أولاً ثم المخصصة من 100.</summary>
    public static int DefaultSortOrder(string button) => button switch
    {
        Expense => 10, CashHandover => 20, EmployeeAdvance => 30,
        ItemTransfer => 40, PurchaseReturn => 50, DeferredPayment => 60, TreasuryTransfer => 70, _ => 80
    };

    public static string NameKey(string button) => button switch
    {
        Expense => "expenses.new",
        CashHandover => "expenses.cash_handover",
        EmployeeAdvance => "expenses.employee_advance",
        ItemTransfer => "expenses.item_transfer",
        PurchaseReturn => "expenses.purchase_return",
        DeferredPayment => "expenses.deferred_payment",
        TreasuryTransfer => "expenses.treasury_transfer",
        _ => "expenses.employee_deduction"
    };

    public static IReadOnlyList<BuiltinCellCatalog> Cells(string button) => button switch
    {
        Expense => new BuiltinCellCatalog[]
        {
            new("branch", "common.branch", "branch"),
            new("date", "common.date", "date"),
            new("supplier", "expenses.supplier", "supplier"),
            new("on_credit", "expenses.on_credit", "bool"),
            new("treasury", "treasury.treasury", "treasury"),
            new("description", "expenses.line_description", "text"),
            new("item", "expenses.item", "item"),
            new("warehouse", "expenses.warehouse", "warehouse"),
            new("quantity", "expenses.quantity", "decimal"),
            new("unit_price", "expenses.unit_price", "decimal"),
            new("cost_center", "expenses.cost_center", "cost_center")
        },
        CashHandover => new BuiltinCellCatalog[]
        {
            new("treasury", "treasury.treasury", "treasury"),
            new("amount", "expenses.cash_handover_amount", "decimal"),
            new("commission", "expenses.handover_commission", "decimal"),
            new("notes", "common.notes", "text")
        },
        EmployeeAdvance => new BuiltinCellCatalog[]
        {
            new("branch", "common.branch", "branch"),
            new("employee", "payroll.loans.employee", "employee"),
            new("source", "payroll.loans.paid_from", "choice"),
            new("account", "payroll.loans.credit_account", "account"),
            new("treasury", "payroll.loans.treasury", "treasury"),
            new("amount", "payroll.loans.advance_amount", "decimal"),
            new("date", "payroll.loans.doc_date", "date"),
            new("installments", "payroll.loans.installments_count", "int"),
            new("notes", "common.notes", "text")
        },
        ItemTransfer => new BuiltinCellCatalog[]
        {
            new("item", "stock.item", "item"),
            new("quantity", "common.quantity", "decimal"),
            new("to_branch", "expenses.transfer_to_branch", "branch")
        },
        PurchaseReturn => new BuiltinCellCatalog[]
        {
            new("source_type", "expenses.return_source_type", "choice"),
            new("supplier", "expenses.supplier", "supplier"),
            new("document", "expenses.return_document", "text"),
            new("date", "expenses.return_date", "date"),
            new("method", "expenses.return_method", "choice"),
            new("treasury", "treasury.treasury", "treasury"),
            new("notes", "common.notes", "text"),
            new("return_quantity", "expenses.return_quantity", "decimal")
        },
        DeferredPayment => new BuiltinCellCatalog[]
        {
            // سطر الاختيار: قائمة غير المسددة وبجانبها بيانات الاستلام،
            // ثم سطر السداد تحته. كل خلية بتعليم وافتراضي واسم عرض.
            new("expense", "expenses.deferred_expense", "deferred_expense"),
            new("branch", "common.branch", "info"),
            new("receipt_date", "expenses.receipt_date", "info"),
            new("item", "common.item", "info"),
            new("quantity", "common.quantity", "info"),
            new("due", "expenses.due_amount", "info"),
            new("receipt_notes", "expenses.receipt_notes", "info"),
            new("amount", "expenses.payment_amount", "decimal"),
            new("treasury", "expenses.payment_treasury", "treasury"),
            new("notes", "common.notes", "text"),
            new("register", "expenses.register_payment", "button")
        },
        TreasuryTransfer => new BuiltinCellCatalog[]
        {
            new("branch", "common.branch", "branch"),
            new("from_treasury", "expenses.from_treasury", "treasury"),
            new("to_treasury", "treasury.to_treasury", "treasury"),
            new("amount", "expenses.transfer_amount", "decimal"),
            new("notes", "common.notes", "text")
        },
        // الحساب من ربط حسابات الترحيل (0369) لا خلية في السطر،
        // والملاحظات شرح إجباري للمصروف فليست خلية قابلة للإخفاء.
        // الخزينة اختيارية: مختارة = صرف فوري منها، فارغة = آجل على المورد.
        _ => new BuiltinCellCatalog[]
        {
            new("branch", "common.branch", "branch"),
            new("supplier", "expenses.supplier", "supplier"),
            new("employee", "payroll.loans.employee", "employee"),
            new("treasury", "treasury.treasury", "treasury"),
            new("amount", "expenses.amount", "decimal")
        }
    };
}