using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MudBlazor;
using MudBlazor.Services;
using Ubp.Application.Contracts;
using Ubp.Application.Services;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Migrations;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Ubp.Web.Endpoints;
using Ubp.Web.Middleware;
using Ubp.Web.Security;
using Ubp.Web.Services;
using Ubp.Web.Startup.Integrations;
using Ubp.Core.Contracts;

namespace Ubp.Web.Startup;

public static partial class ServiceRegistration
{
    public static IServiceCollection AddUbpServices(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddValidatedUbpOptions(configuration);

        services.AddSingleton(sp => sp.GetRequiredService<IOptions<DatabaseOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<JwtOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<BootstrapOptions>>().Value);
        services.AddSingleton<IDbConnectionFactory>(sp =>
            new NpgsqlConnectionFactory(sp.GetRequiredService<DatabaseOptions>()));
        services.AddSingleton(sp => new QaConnectionFactory(sp.GetRequiredService<DatabaseOptions>()));
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<PasswordHasher>();
        services.AddScoped<UserManualSource>();
        services.AddScoped<UserManualSourceReader>();
        services.AddScoped<UserManualGenerator>();
        services.AddSingleton<TokenService>();
        services.AddScoped<IAccessTokenIssuer, TokenIssuerAdapter>();
        services.AddScoped<DataSeeder>();
        services.AddMemoryCache();
        services.AddUbpDataProtection(configuration);
        services.Configure<OutboxOptions>(configuration.GetSection("Outbox"));
        services.Configure<WhatsAppOptions>(configuration.GetSection("WhatsApp"));
        services.AddHttpClient("whatsapp");
        services.AddHttpClient(AttendanceSyncService.HttpClientName);
        services.AddHostedService<AttendanceSyncWorker>();
        services.AddHostedService<OutboxDispatcher>();
        services.Configure<BiOptions>(configuration.GetSection("Bi"));
        services.AddHostedService<BiRefreshWorker>();
        services.Configure<AssetMeterSyncOptions>(configuration.GetSection("Assets:Sync"));
        services.AddHostedService<SalesMeterSyncWorker>();
        services.AddHostedService<ShiftAutoCloseWorker>();
        services.AddUbpRateLimiting();

        AddRepositories(services);
        AddApplicationServices(services);

        services.AddHttpContextAccessor();
        services.AddScoped<UserContext>();
        services.AddScoped<UiCulture>();
        services.AddSingleton<DatabaseExportFileStore>();
        services.AddSingleton<ManualScreenshotStore>();
        services.AddSingleton<Translator>();
        services.AddTransient<MudLocalizer, UbpMudLocalizer>();

        services.AddMudServices(config =>
        {
            config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomStart;
            config.SnackbarConfiguration.NewestOnTop = true;
            config.SnackbarConfiguration.ShowCloseIcon = true;
            config.SnackbarConfiguration.VisibleStateDuration = 4000;
        });

        services.AddAuthentication("Smart")
            .AddPolicyScheme("Smart", "Cookie or Bearer", options =>
            {
                options.ForwardDefaultSelector = context =>
                    context.Request.Headers.ContainsKey("Authorization") ? "Bearer" : "UbpCookie";
            })
            .AddCookie("UbpCookie", options =>
            {
                options.Cookie.Name = "ubp_auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.LoginPath = "/login";
                options.AccessDeniedPath = "/forbidden";
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = false;
            })
            .AddJwtBearer("Bearer");

        services.AddOptions<JwtBearerOptions>("Bearer")
            .Configure<IOptions<JwtOptions>>((options, jwtAccessor) =>
            {
                var jwt = jwtAccessor.Value;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(
                        System.Text.Encoding.UTF8.GetBytes(jwt.Key)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30)
                };
            });

        services.AddAuthorization();
        services.AddCascadingAuthenticationState();
        services.AddRazorComponents().AddInteractiveServerComponents();
        return services;
    }

    private static void AddRepositories(IServiceCollection services)
    {
        services.AddScoped<ISettingsRepository, SettingsRepository>();
        services.AddScoped<IBranchRepository, BranchRepository>();
        services.AddScoped<IWarehouseRepository, WarehouseRepository>();
        services.AddScoped<ICurrencyRepository, CurrencyRepository>();
        services.AddScoped<ICustomFieldRepository, CustomFieldRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IRoleRepository, RoleRepository>();
        services.AddScoped<IPermissionRepository, PermissionRepository>();
        services.AddScoped<IAuditRepository, AuditRepository>();
        services.AddScoped<ISessionRepository, SessionRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<ISchemaAdminRepository, SchemaAdminRepository>();
        services.AddScoped<IQaRepository, QaRepository>();
        services.AddScoped<IDocumentSequenceRepository, DocumentSequenceRepository>();
        services.AddScoped<IUnitRepository, UnitRepository>();
        services.AddScoped<IItemCategoryRepository, ItemCategoryRepository>();
        services.AddScoped<IItemRepository, ItemRepository>();
        services.AddScoped<IPartnerRepository, PartnerRepository>();
        services.AddScoped<IPeriodRepository, PeriodRepository>();
        services.AddScoped<IStockDocumentRepository, StockDocumentRepository>();
        services.AddScoped<IStockPostingRepository, StockPostingRepository>();
        services.AddScoped<IStocktakeRepository, StocktakeRepository>();
        services.AddScoped<IStocktakeSettlementRepository, StocktakeSettlementRepository>();
        services.AddScoped<IStockReportRepository, StockReportRepository>();
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<ICostCenterRepository, CostCenterRepository>();
        services.AddScoped<IJournalRepository, JournalRepository>();
        services.AddScoped<IJournalEntryRepository, JournalEntryRepository>();
        services.AddScoped<IJournalPostingRepository, JournalPostingRepository>();
        services.AddScoped<IAccountingSettingsRepository, AccountingSettingsRepository>();
        services.AddScoped<IAccountingReportRepository, AccountingReportRepository>();
        services.AddScoped<IStockAccountingRepository, StockAccountingRepository>();
        services.AddScoped<IEmployeeRepository, EmployeeRepository>();
        services.AddScoped<IPayrollFoundationRepository, PayrollFoundationRepository>();
        services.AddScoped<IPayrollConfigurationRepository, PayrollConfigurationRepository>();
        services.AddScoped<IPayrollRunRepository, PayrollRunRepository>();
        services.AddScoped<IPayrollPaymentPostingRepository, PayrollPaymentPostingRepository>();
        services.AddScoped<IPayrollOperationsRepository, PayrollOperationsRepository>();
        // منافذ Core الضيقة التي تستخدمها الشاشات (بدل اعتماد الواجهة على Infrastructure)
        services.AddScoped<IPayrollAttendanceQueries>(sp => (IPayrollAttendanceQueries)sp.GetRequiredService<IPayrollOperationsRepository>());
        services.AddScoped<IEmployeeOptionsQuery>(sp => (IEmployeeOptionsQuery)sp.GetRequiredService<IEmployeeRepository>());
        services.AddScoped<IPayrollGroupsQuery>(sp => (IPayrollGroupsQuery)sp.GetRequiredService<IPayrollFoundationRepository>());
        services.AddScoped<IPayrollDraftPaymentsQuery>(sp => (IPayrollDraftPaymentsQuery)sp.GetRequiredService<IPayrollPaymentPostingRepository>());
        services.AddScoped<IAttendanceDeviceRepository, AttendanceDeviceRepository>();
        services.AddScoped<AttendanceIngestService>();
        services.AddScoped<AttendanceSyncService>();
        services.AddScoped<AttendanceFileImportService>();
        services.AddScoped<AttendanceCorrectionService>();
        services.AddSingleton<GenericHttpJsonAttendanceAdapter>();
        services.AddSingleton<IAttendanceDeviceAdapter>(sp =>
            sp.GetRequiredService<GenericHttpJsonAttendanceAdapter>());
        services.AddScoped<PayrollPaymentSettingsService>();
        services.AddScoped<IPayrollStatutoryRepository, PayrollStatutoryRepository>();
        services.AddScoped<IPayrollReportingRepository, PayrollReportingRepository>();
        services.AddScoped<IPayrollReportGroupingRepository, PayrollReportGroupingRepository>();
        services.AddScoped<IPayrollSimulationRepository, PayrollSimulationRepository>();
        services.AddScoped<IPayrollSettlementRepository, PayrollSettlementRepository>();
        services.AddScoped<IPayrollAllocationRepository, PayrollAllocationRepository>();
        services.AddScoped<IPayrollLeaveBalanceRepository, PayrollLeaveBalanceRepository>();
        services.AddScoped<IPayrollShiftRepository, PayrollShiftRepository>();
        services.AddScoped<IPayrollOpeningBalanceRepository, PayrollOpeningBalanceRepository>();
        services.AddScoped<IPayrollCommissionRepository, PayrollCommissionRepository>();
        services.AddScoped<IPayrollValidationRepository, PayrollValidationRepository>();
        services.AddScoped<IPayrollSetupRepository, PayrollSetupRepository>();
        services.AddScoped<IPayrollCalculationAlertRepository, PayrollCalculationAlertRepository>();
        services.AddScoped<ITaxRepository, TaxRepository>();
        services.AddScoped<IPaymentTermRepository, PaymentTermRepository>();
        services.AddScoped<IPriceListRepository, PriceListRepository>();
        services.AddScoped<IServiceRecipeRepository, ServiceRecipeRepository>();
        services.AddScoped<IBranchSettingsRepository, BranchSettingsRepository>();
        services.AddScoped<ICommercialDocumentRepository, CommercialDocumentRepository>();
        services.AddScoped<ITreasuryRepository, TreasuryRepository>();
        services.AddScoped<IShiftGate>(sp => sp.GetRequiredService<ITreasuryRepository>());
        services.AddScoped<IBookingRepository, BookingRepository>();
        services.AddScoped<IAppointmentRepository, AppointmentRepository>();
        services.AddScoped<IBookingExecutionRepository, BookingExecutionRepository>();
        services.AddScoped<ISalesInvoiceRepository, SalesInvoiceRepository>();
        services.AddScoped<ISalesFinanceRepository, SalesFinanceRepository>();
        services.AddScoped<IPosRepository, PosRepository>();
        services.AddScoped<IEmployeeSessionRepository, EmployeeSessionRepository>();
        services.AddScoped<IBookingCollectionRepository, BookingCollectionRepository>();
        services.AddScoped<IBookingChargeRepository, BookingChargeRepository>();
        services.AddScoped<IBookingSettlementRepository, BookingSettlementRepository>();
        services.AddScoped<IBranchWhatsAppSettingsRepository, BranchWhatsAppSettingsRepository>();
        services.AddScoped<IWhatsAppInboundRepository, WhatsAppInboundRepository>();
        services.AddScoped<IFollowUpRepository, FollowUpRepository>();
        services.AddScoped<IFacebookCustomerRepository, FacebookCustomerRepository>();
        services.AddScoped<IOperatingExpenseRepository, OperatingExpenseRepository>();
        services.AddScoped<IExpenseButtonRepository, ExpenseButtonRepository>();
        services.AddScoped<IBuiltinExpenseButtonRepository, BuiltinExpenseButtonRepository>();
        services.AddScoped<IServiceTransferRepository, ServiceTransferRepository>();
        services.AddScoped<IEmployeeAdvanceRepository, EmployeeAdvanceRepository>();
        services.AddScoped<IBranchDistributionRepository, BranchDistributionRepository>();
        services.AddScoped<IReviewAdjustmentRepository, ReviewAdjustmentRepository>();
        services.AddScoped<IShiftEditRepository, ShiftEditRepository>();
        services.AddScoped<IUserFavoriteScreenRepository, UserFavoriteScreenRepository>();
    }

}
