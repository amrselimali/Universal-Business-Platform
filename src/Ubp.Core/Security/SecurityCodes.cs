namespace Ubp.Core.Security;

public static class PermissionScope
{
    public const short Own = 0;
    public const short Branches = 1;
    public const short All = 2;

    public static short Normalize(short value) => value is >= 0 and <= 2 ? value : Branches;
    public static short Max(short a, short b) => Normalize(a) >= Normalize(b) ? Normalize(a) : Normalize(b);
}

public static class ScreenCodes
{
    public const string Dashboard = "DASHBOARD";
    public const string Notifications = "NOTIFICATIONS";
    public const string ReportsCenter = "REPORTS_CENTER";
    public const string SettingsGeneral = "SETTINGS_GENERAL";
    public const string Branches = "BRANCHES";
    public const string Warehouses = "WAREHOUSES";
    public const string Currencies = "CURRENCIES";
    public const string CustomFields = "CUSTOM_FIELDS";
    public const string Users = "USERS";
    public const string Roles = "ROLES";
    public const string AuditLog = "AUDIT_LOG";
    public const string DatabaseAdmin = "DATABASE_ADMIN";
    public const string SystemHealth = "SYSTEM_HEALTH";
    public const string ImportTool = "IMPORT_TOOL";
    public const string UserManual = "USER_MANUAL";
    /// <summary>إعدادات أبلكيشن الموبايل للموظفين (الشاشات والأعمدة والعمليات) — 0225.</summary>
    public const string MobileAppSettings = "MOBILE_APP_SETTINGS";
    public const string Assets = "ASSETS";
    public const string AssetMaintenance = "ASSET_MAINTENANCE";
    public const string AssetDepreciation = "ASSET_DEPRECIATION";
    public const string QaCenter = "QA_CENTER";
    public const string Units = "UNITS";
    public const string ItemCategories = "ITEM_CATEGORIES";
    public const string Items = "ITEMS";
    public const string Customers = "CUSTOMERS";
    public const string CustomerAppRequests = "CUSTOMER_APP_REQUESTS";
    public const string Suppliers = "SUPPLIERS";
    public const string StockDocuments = "STOCK_DOCUMENTS";
    public const string Stocktake = "STOCKTAKE";
    /// <summary>شاشة تسويات الجرد بصلاحيات مستقلة عن شاشة الجرد.</summary>
    public const string StocktakeSettlements = "STOCKTAKE_SETTLEMENTS";
    public const string FinancialPeriods = "FINANCIAL_PERIODS";
    public const string StockReports = "STOCK_REPORTS";
    public const string Accounts = "ACCOUNTS";
    public const string CostCenters = "COST_CENTERS";
    public const string Journals = "JOURNALS";
    public const string AccountingSettings = "ACCOUNTING_SETTINGS";
    public const string JournalEntries = "JOURNAL_ENTRIES";
    public const string JournalEntry = "JOURNAL_ENTRY";
    public const string OpeningBalances = "OPENING_BALANCES";
    public const string StockPostingCenter = "STOCK_POSTING";
    public const string OperatingExpenses = "OPERATING_EXPENSES";
    public const string LedgerReport = "LEDGER_REPORT";
    public const string TrialBalanceReport = "TRIAL_BALANCE_REPORT";
    public const string PartyStatementReport = "PARTY_STATEMENT_REPORT";
    public const string BranchCurrentStatementReport = "BRANCH_CURRENT_STATEMENT_REPORT";
    public const string CostCenterReport = "COST_CENTER_REPORT";
    public const string StockVsGlReport = "STOCK_VS_GL_REPORT";
    public const string Employees = "EMPLOYEES";
    public const string Taxes = "TAXES";
    public const string PaymentTerms = "PAYMENT_TERMS";
    public const string PriceLists = "PRICE_LISTS";
    public const string PurchaseInvoices = "PURCHASE_INVOICES";
    public const string PurchaseReturns = "PURCHASE_RETURNS";
    public const string PurchaseAging = "PURCHASE_AGING";
    public const string Treasuries = "TREASURIES";
    public const string TreasuryVouchers = "TREASURY_VOUCHERS";
    public const string TreasuryShifts = "TREASURY_SHIFTS";
    public const string TreasuryReconciliation = "TREASURY_RECONCILIATION";
    public const string SalesBookings = "SALES_BOOKINGS";
    public const string SalesAppointments = "SALES_APPOINTMENTS";
    public const string Reservations = "SALES_RESERVATIONS";
    public const string SalesInvoices = "SALES_INVOICES";
    public const string SalesReturns = "SALES_RETURNS";
    public const string SalesSettlements = "SALES_SETTLEMENTS";
    public const string SalesExpiredBookings = "SALES_EXPIRED_BOOKINGS";
    public const string SalesDueCollections = "SALES_DUE_COLLECTIONS";
    public const string AgingReport = "AGING_REPORT";
    public const string PostingCenter = "POSTING_CENTER";
    public const string PosTerminal = "POS_TERMINAL";
    public const string PosReceipts = "POS_RECEIPTS";
    public const string FollowUps = "FOLLOW_UPS";
    public const string FacebookCustomers = "FACEBOOK_CUSTOMERS";
    public const string PayrollItems = "PAYROLL_ITEMS";
    public const string PayrollItemPolicies = "PAYROLL_ITEM_POLICIES";
    public const string PayrollRuns = "PAYROLL_RUNS";
    public const string PayrollNetCalculation = "PAYROLL_NET_CALCULATION";
    public const string PayrollAttendance = "PAYROLL_ATTENDANCE";
    public const string PayrollLeaves = "PAYROLL_LEAVES";
    public const string PayrollAdjustments = "PAYROLL_ADJUSTMENTS";
    public const string PayrollLoans = "PAYROLL_LOANS";
    public const string PayrollDashboard = "PAYROLL_DASHBOARD";
    public const string PayrollCalendars = "PAYROLL_CALENDARS";
    public const string PayrollGroups = "PAYROLL_GROUPS";
    public const string PayrollAttendanceDevices = "PAYROLL_ATTENDANCE_DEVICES";
    public const string PayrollEmployees = "PAYROLL_EMPLOYEES";
    public const string PayrollComponents = "PAYROLL_COMPONENTS";
    public const string PayrollFormulaRules = "PAYROLL_FORMULA_RULES";
    public const string PayrollDataSourceMapping = "PAYROLL_DATA_SOURCE_MAPPING";
    public const string PayrollDistributionRules = "PAYROLL_DISTRIBUTION_RULES";
    public const string PayrollTaxConfiguration = "PAYROLL_TAX_CONFIGURATION";
    public const string PayrollTaxTreatments = "PAYROLL_TAX_TREATMENTS";
    public const string PayrollInsuranceStatuses = "PAYROLL_INSURANCE_STATUSES";
    public const string PayrollComprehensiveHealthStatuses = "PAYROLL_COMPREHENSIVE_HEALTH_STATUSES";
    public const string PayrollInsuranceConfiguration = "PAYROLL_INSURANCE_CONFIGURATION";
    public const string PayrollHealthInsurance = "PAYROLL_HEALTH_INSURANCE";
    public const string PayrollGrossUp = "PAYROLL_GROSS_UP";
    public const string PayrollFinalSettlement = "PAYROLL_FINAL_SETTLEMENT";
    public const string PayrollReviewApproval = "PAYROLL_REVIEW_APPROVAL";
    public const string PayrollPosting = "PAYROLL_POSTING";
    public const string PayrollPayments = "PAYROLL_PAYMENTS";
    public const string PayrollAudit = "PAYROLL_AUDIT";
    public const string PayrollReports = "PAYROLL_REPORTS";
    public const string PayrollAnnualTaxSettlement = "PAYROLL_ANNUAL_TAX_SETTLEMENT";
    public const string PayrollOpeningBalances = "PAYROLL_OPENING_BALANCES";
    public const string PayrollCommissions = "PAYROLL_COMMISSIONS";
    public const string PayrollValidationOutputs = "PAYROLL_VALIDATION_OUTPUTS";
    public const string PayrollSetup = "PAYROLL_SETUP";
}

public static class ActionCodes
{
    public const string View = "VIEW";
    public const string MarkAsRead = "MARK_AS_READ";
    public const string ClearAll = "CLEAR_ALL";
    public const string Add = "ADD";
    public const string Create = "CREATE";
    /// <summary>صلاحية مستقلة: إضافة الأرصدة الافتتاحية للعملاء — 0104.</summary>
    public const string AddOpeningBalances = "ADD_OPENING_BALANCES";
    /// <summary>صلاحية مستقلة: تعديل الأرصدة الافتتاحية القائمة قبل أي تنفيذ أو تحصيل.</summary>
    public const string EditOpeningBalances = "EDIT_OPENING_BALANCES";
    /// <summary>تعديل جزئي لبيانات اتصال العميل (الهاتف/واتساب) دون صلاحية التعديل الكاملة.</summary>
    public const string EditContact = "EDIT_CONTACT";
    /// <summary>تفعيل/إعادة تعيين/إيقاف حساب العميل في تطبيق العملاء — 0225.</summary>
    public const string ManageCustomerApp = "MANAGE_CUSTOMER_APP";
    public const string Edit = "EDIT";
    public const string Delete = "DELETE";
    public const string ToggleActive = "TOGGLE_ACTIVE";
    public const string LinkBranches = "LINK_BRANCHES";
    public const string ManageBranches = "MANAGE_BRANCHES";
    public const string ManageWarehouses = "MANAGE_WAREHOUSES";
    public const string ManageRoles = "MANAGE_ROLES";
    public const string ManagePermissions = "MANAGE_PERMISSIONS";
    public const string ResetPassword = "RESET_PASSWORD";
    public const string Unlock = "UNLOCK";
    public const string RunMigrations = "RUN_MIGRATIONS";
    public const string EditRows = "EDIT_ROWS";
    /// <summary>استعراض بيانات أي جدول (قراءة فقط) — صلاحية مستقلة عن تصدير الجداول.</summary>
    public const string BrowseData = "BROWSE_DATA";
    /// <summary>تصدير جدول منفرد إلى Excel — صلاحية مستقلة.</summary>
    public const string ExportTable = "EXPORT_TABLE";
    /// <summary>تصدير قاعدة البيانات بالكامل إلى ملف Excel واحد — صلاحية مستقلة.</summary>
    public const string ExportDatabase = "EXPORT_DATABASE";
    public const string RunTests = "RUN_TESTS";
    public const string Post = "POST";
    public const string Reverse = "REVERSE";
    public const string Receive = "RECEIVE";
    public const string ClosePeriod = "CLOSE_PERIOD";
    public const string ReopenPeriod = "REOPEN_PERIOD";
    public const string CreateRoot = "CREATE_ROOT";
    public const string CreateChild = "CREATE_CHILD";
    public const string Move = "MOVE";
    public const string LoadDefaultTree = "LOAD_DEFAULT_TREE";
    public const string Open = "OPEN";
    public const string Copy = "COPY";
    public const string CancelEntry = "CANCEL";
    public const string SaveDraft = "SAVE_DRAFT";
    /// <summary>تعديل إيصال قبض بعد الترحيل أو بعد إغلاق الشفت — صلاحية مستقلة عن حفظ المسودة.</summary>
    public const string EditReceipt = "EDIT_RECEIPT";
    /// <summary>تعديل خدمة منفذة (عكس + إيصال تنفيذ معدّل) — صلاحية مستقلة عن التنفيذ.</summary>
    public const string EditExecuted = "EDIT_EXECUTED";
    public const string AddLine = "ADD_LINE";
    public const string DeleteLine = "DELETE_LINE";
    public const string AutoBalance = "AUTO_BALANCE";
    public const string SelectParty = "SELECT_PARTY";
    public const string DistributeCost = "DISTRIBUTE_COST";
    public const string Print = "PRINT";
    public const string ImportCsv = "IMPORT_CSV";
    public const string AutoBalanceEquity = "AUTO_BALANCE_EQUITY";
    public const string Preview = "PREVIEW";
    public const string GenerateSingle = "GENERATE_SINGLE";
    public const string GenerateAll = "GENERATE_ALL";
    public const string OpenEntry = "OPEN_ENTRY";
    public const string CheckCompleteness = "CHECK_COMPLETENESS";
    public const string EnableAutoPost = "ENABLE_AUTO_POST";
    public const string Save = "SAVE";
    public const string SaveFilter = "SAVE_FILTER";
    public const string SetMain = "SET_MAIN";
    public const string AddMeterReading = "ADD_METER_READING";
    public const string OpenMaintenance = "OPEN_MAINTENANCE";
    public const string CloseMaintenance = "CLOSE_MAINTENANCE";
    public const string RunDepreciation = "RUN_DEPRECIATION";
    public const string ReleaseReservation = "RELEASE_RESERVATION";
    public const string ExtendReservation = "EXTEND_RESERVATION";
    public const string RetryOutbox = "RETRY_OUTBOX";
    public const string CancelOutbox = "CANCEL_OUTBOX";
    public const string DeleteFilter = "DELETE_FILTER";
    public const string ExportCsv = "EXPORT_CSV";
    public const string ExportXlsx = "EXPORT_XLSX";
    public const string ManageItems = "MANAGE_ITEMS";
    public const string EditLines = "EDIT_LINES";
    public const string ManageDefaults = "MANAGE_DEFAULTS";
    public const string ManageMethods = "MANAGE_METHODS";
    public const string Close = "CLOSE";
    public const string Reopen = "REOPEN";
    public const string Confirm = "CONFIRM";
    public const string AssignOthers = "ASSIGN_OTHERS";
    public const string Execute = "EXECUTE";
    public const string Manage = "MANAGE";
    public const string Approve = "APPROVE";
    public const string Export = "EXPORT";
    public const string ViewUnposted = "VIEW_UNPOSTED";
    public const string Reconcile = "RECONCILE";
    public const string Checkout = "CHECKOUT";
    public const string Complete = "COMPLETE";
    public const string Collect = "COLLECT";
    public const string SendWhatsApp = "SEND_WHATSAPP";
    public const string TransferService = "TRANSFER_SERVICE";
    /// <summary>تكويد عميل فيس بوك كعميل عادي — صلاحية مستقلة.</summary>
    public const string ConvertCustomer = "CONVERT_CUSTOMER";
    /// <summary>إصلاح/عكس تحويلات خدمات قديمة بلا تخصيص رصيد مدفوع — 0315.</summary>
    public const string RepairServiceTransfers = "REPAIR_SERVICE_TRANSFERS";
    /// <summary>إتمام تحصيل الخدمات المحجوزة من نقطة البيع (زر «اتمام» في نافذة التحصيل).</summary>
    public const string CompleteCollection = "COMPLETE_COLLECTION";
    /// <summary>تسوية حساب عميل للخدمات المحجوزة (استهلاك المتبقي وإيصال وقيد) — 0096.</summary>
    public const string SettleAccount = "SETTLE_ACCOUNT";
    /// <summary>تصحيح سعر بند خدمة محجوزة بعد التثبيت/المراجعة بقيد تسوية مستقل — 0237.</summary>
    public const string AdjustPrice = "ADJUST_PRICE";
    /// <summary>تحميل جلسة محجوزة على موظف (سداد غير نقدي يُخصم من المرتب بعد اعتماد الشفت) — 0283.</summary>
    public const string ChargeToEmployee = "CHARGE_TO_EMPLOYEE";
    /// <summary>تحميل جلسة محجوزة على حساب مختار (سداد غير نقدي بلا أثر مرتبات) — 0283.</summary>
    public const string ChargeToAccount = "CHARGE_TO_ACCOUNT";
    /// <summary>تسجيل جلسات الموظفين من نقطة البيع — صلاحية مستقلة عن إتمام البيع — 0352.</summary>
    public const string EmployeeSessions = "EMPLOYEE_SESSIONS";
    /// <summary>إيداع دفعة مقدمة غير مخصصة لعميل من نقطة البيع — صلاحية مستقلة — 0358.</summary>
    public const string UnallocatedAdvanceDeposit = "UNALLOCATED_ADVANCE_DEPOSIT";
    /// <summary>استخدام رصيد دفعة مقدمة غير مخصصة كطريقة سداد — صلاحية مستقلة — 0360.</summary>
    public const string UnallocatedAdvanceUse = "UNALLOCATED_ADVANCE_USE";
    /// <summary>استرداد نقدي من دفعة مقدمة غير مخصصة من تسوية العميلة — صلاحية مستقلة — 0361.</summary>
    public const string UnallocatedAdvanceRefund = "UNALLOCATED_ADVANCE_REFUND";
    /// <summary>تسوية فرق عدّاد الجهاز من تقرير الشفت — صلاحية مستقلة عن تعديل الشفت وإدارة الأصول — 0355.</summary>
    public const string MeterDifferenceSettlement = "METER_DIFFERENCE_SETTLEMENT";
    /// <summary>تحويل بين الخزائن من مصروفات التشغيل — صلاحية مستقلة — 0363.</summary>
    public const string TreasuryTransfer = "TREASURY_TRANSFER";
    /// <summary>توزيع سلفة/جزاء/مصروف على الفروع — صلاحية مستقلة — 0371.</summary>
    public const string BranchDistribution = "BRANCH_DISTRIBUTION";
    /// <summary>ملحق جلسة منفذة من الخدمات المحجوزة — صلاحية مستقلة لا تُمنح لأي دور تلقائيًا — 0374.</summary>
    public const string SessionSupplement = "SESSION_SUPPLEMENT";
    /// <summary>إدارة تصنيفات العملاء/الموردين من شاشة الأطراف.</summary>
    public const string ManageCategories = "MANAGE_CATEGORIES";
    /// <summary>حساب دورة مرتبات / حساب تجريبي.</summary>
    public const string Calculate = "CALCULATE";
    /// <summary>صرف المرتبات (منفصل عن الاعتماد والترحيل).</summary>
    public const string Pay = "PAY";
    /// <summary>
    /// التحكم في حقول السلفة الحساسة عند إضافة سلفة: مصدر الصرف (خزينة/حساب)،
    /// تاريخ المستند، وعدد الأقساط. بلا الصلاحية: الحقول لا تظهر، والمصدر خزينة الفرع،
    /// والتاريخ يوم التسجيل، والأقساط 1 — 0280.
    /// </summary>
    public const string AdvanceSourceControl = "ADVANCE_SOURCE_CONTROL";
    /// <summary>تجاوز ملاحظة/رفع خصم — بصلاحية مستقلة وسبب.</summary>
    public const string Override = "OVERRIDE";
    /// <summary>عرض تفاصيل مرتب موظف (بيانات حساسة).</summary>
    public const string ViewDetail = "VIEW_DETAIL";
    /// <summary>تشغيل محاكاة صافي المرتب.</summary>
    public const string Simulate = "SIMULATE";
    /// <summary>عرض أساسي فقط لبيانات الموظف: الاسم والهاتف وتاريخ التعيين.</summary>
    public const string ViewBasic = "VIEW_BASIC";
    /// <summary>تسجيل مبدئي لموظف (اسم + هاتف + تاريخ تعيين) بحالة مبدئي.</summary>
    public const string Register = "REGISTER";
    /// <summary>تسجيل مبدئي لموظف جديد بالبيانات الأساسية فقط (اسم/هاتف/تاريخ تعيين) — صلاحية مستقلة عن CREATE.</summary>
    public const string RegisterBasic = "REGISTER_BASIC";
    /// <summary>استكمال بيانات ملف المرتب (بيانات وظيفية/مالية/تأمينية).</summary>
    public const string CompleteData = "COMPLETE_DATA";
    /// <summary>تعديل البيانات الحساسة (رقوم قومي/تأميني/ضريبي/بنكي) — منفصلة عن الاستكمال.</summary>
    public const string SensitiveEdit = "SENSITIVE_EDIT";
    /// <summary>إدارة إظهار/إلزام حقول الموظف لكل شركة.</summary>
    public const string FieldsManage = "FIELDS_MANAGE";
    /// <summary>فحص النقدية المتاحة في شاشة الشفتات — صلاحية منفصلة تمنح لمن يفحص.</summary>
    public const string CheckCashAvailability = "CHECK_CASH_AVAILABILITY";
    /// <summary>علامات Audit على صفوف تقرير الشفت المغلق تحت المراجعة — 0317.</summary>
    public const string Audit = "AUDIT";
    /// <summary>إصلاح تخصيص تسويات شفتات الدكتور الخارجي القديمة — 0321.</summary>
    public const string RepairExternalDoctorSettlements =
        "REPAIR_EXTERNAL_DOCTOR_SETTLEMENTS";
    /// <summary>إصلاح تخصيص فرق تسويات شراء خدمة أخرى القديمة — 0323.</summary>
    public const string RepairSettlementDifference =
        "REPAIR_SETTLEMENT_DIFFERENCE";
    /// <summary>إصلاح تخصيص إيصالات تحصيل قديمة تجاوزت صافي السند — صلاحية مستقلة لا تُمنح افتراضياً.</summary>
    public const string RepairReceiptAllocations = "REPAIR_RECEIPT_ALLOCATIONS";
    /// <summary>عرض موظفي الإدارة العليا المحجوبين — صلاحية مستقلة لا تُمنح افتراضياً — 0326.</summary>
    public const string ViewSeniorManagement = "VIEW_SENIOR_MANAGEMENT";
    /// <summary>إظهار الخلايا الافتراضية غير المعلّمة في أزرار المصروفات المخصصة — 0335.</summary>
    public const string ShowExpenseButtonDefaults = "SHOW_EXPENSE_BUTTON_DEFAULTS";
    /// <summary>إظهار عمود الحالة في جدول مصروفات تشغيلية — صلاحية مستقلة لا تُمنح افتراضياً — 0342.</summary>
    public const string ShowExpenseStatusColumn = "SHOW_EXPENSE_STATUS_COLUMN";
    /// <summary>إظهار عمود الإجراءات في جدول مصروفات تشغيلية — صلاحية مستقلة لا تُمنح افتراضياً — 0342.</summary>
    public const string ShowExpenseActionsColumn = "SHOW_EXPENSE_ACTIONS_COLUMN";
}
