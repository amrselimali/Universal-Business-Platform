using Ubp.Application.Services;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Tests;

public sealed partial class TestDb
{
    public MobileAppService MobileApp() => new(new MobileAppRepository(Factory), Reservations(),
        Executions(), MasterData(), BranchService(), Permissions(), new AuditService(AuditRepo));
}
