using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Domain.Generated;
using Erp.IntegrationTests.Access;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Audit;

/// <summary>
/// A salary-class change in the change log for the audit tests. S1.35a, S1.36b, S1.39a and S1.44a closed the generated writes of the salary-class records the tests used,
/// and S1.43 closed those of the final settlement header (its service writes it); no salary-class record with a generated update is left, so the change is saved through the
/// customer's own HR context in a scope of the API host, as a service saves it: the same change-log writer, the customer's key and field security apply.
/// </summary>
internal static class AuditSalaryChange
{
    public static async Task SetSettlementNetAsync(AccessHarness h, Guid settlementId, decimal net, CancellationToken ct)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(h.Fixture.Options.ConnectionString))
        {
            await cp.OpenAsync(ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, h.Code, ct))!;
        }

        var dataSource = await h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, ct);
        var licence = await h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, ct);
        await using var scope = h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        var db = scope.ServiceProvider.GetRequiredService<Erp.Hrm.Infrastructure.Generated.HrmDbContext>();
        var row = await db.Set<FinalSettlement>().FirstAsync(s => s.Id == settlementId, ct);
        row.NetAmount = net;
        row.RowVersion++;
        await db.SaveChangesAsync(ct);
    }
}
