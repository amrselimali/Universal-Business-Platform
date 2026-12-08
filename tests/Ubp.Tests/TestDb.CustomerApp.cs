using Ubp.Application.Services;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;

namespace Ubp.Tests;

public sealed partial class TestDb
{
    public CustomerAppRepository CustomerAppRepo => new(Factory);

    public CustomerAppAdminService CustomerAppAdmin() => new(CustomerAppRepo, PartnerRepo,
        new PasswordHasher(), Permissions(), new AuditService(AuditRepo));

    public CustomerAppService CustomerApp() => new(CustomerAppRepo,
        new ReservationRepository(Factory), CustomerAppAdmin(), new PasswordHasher());

    public CustomerAppStoreRepository CustomerAppStoreRepo => new(Factory);

    public CustomerAppStoreService CustomerAppStore() => new(CustomerAppStoreRepo, CustomerAppAdmin());

    public CustomerAppStoreAdminService CustomerAppStoreAdmin() => new(CustomerAppStoreRepo, Permissions(),
        new AuditService(AuditRepo));
}
