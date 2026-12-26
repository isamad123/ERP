using System.Globalization;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Devices;

/// <summary>
/// The attendance devices in the connector manager (slice S1.74d, FR-ADM-INT-03): one connector per make, with how many devices it has. Devices are set up on their own screen; the manager shows counts, never
/// a device's address. The check asks every device that can be read for its health through its own driver and breaker; a device that sends its punches itself has nothing to be asked.
/// </summary>
internal sealed class DeviceConnector(HrmDbContext db, DeviceRuntime runtime, ITenantContext tenant, IServiceProvider services) : IConnectorProvider
{
    /// <summary>The most devices one check asks; a check is a sample of the connection, the devices screen shows every device.</summary>
    private const int MostAsked = 50;

    public ConnectorDescription Description { get; } = new("biometric_device", "biometric_devices", "screen", "/time/devices", true,
        [new("devices", "connectors.field.devices", "number", true), new("offline", "connectors.field.offline", "number", false)]);

    public async Task<IReadOnlyList<ConnectorInstance>> InstancesAsync(CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<Row>($"""
            select c.id as "Id", coalesce(c.name_i18n ->> 'en', c.code) as "Name", c.status as "Status", count(d.id)::int as "Devices", (count(d.id) filter (where d.status = 'offline'))::int as "Offline", max(d.last_sync_at) as "Last"
            from itg.connectors c left join hrm.attendance_devices d on d.connector_id = c.id and not d.is_deleted and d.status <> 'retired'
            where c.kind = 'biometric' group by c.id order by c.code
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new ConnectorInstance(r.Id, r.Name, r.Status, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["devices"] = r.Devices.ToString(CultureInfo.InvariantCulture),
            ["offline"] = r.Offline.ToString(CultureInfo.InvariantCulture),
        }, null, r.Last))];
    }

    public async Task<ConnectorCheckResult> CheckAsync(Guid? instanceId, CancellationToken cancellationToken)
    {
        var devices = await db.Set<AttendanceDevice>().AsNoTracking().Where(d => d.ConnectorId == instanceId && !d.IsDeleted && d.Status != "retired").OrderBy(d => d.Id).Take(MostAsked).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (devices.Count == 0)
        {
            return new(ConnectorOutcomes.NotConfigured);
        }

        var guard = services.GetRequiredService<IOutboundGuard>();
        var breakers = services.GetRequiredService<ConnectorBreakers>();
        var providers = await runtime.ProvidersAsync(devices.Select(d => d.ConnectorId), cancellationToken).ConfigureAwait(false);
        int blocked = 0, paused = 0, failed = 0;
        foreach (var device in devices)
        {
            if (guard.IsCopy && !guard.MayReach(OutboundChannels.Device, device.SerialNo))
            {
                blocked++;
                continue;
            }

            if (runtime.Driver(providers.GetValueOrDefault(device.ConnectorId)) is not { CanPull: true } driver)
            {
                failed += device.Status == "offline" ? 1 : 0; // it sends by itself: silent for too long is all there is to know
                continue;
            }

            var key = DeviceSyncJob.BreakerKey(tenant.TenantCode, device.Id);
            if (!breakers.MayTry(key, BreakerPolicy.Default))
            {
                paused++;
                continue;
            }

            var reachable = false;
            try
            {
                reachable = (await driver.CheckHealthAsync(await runtime.ConnectionAsync(device, true, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)).Reachable;
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                reachable = false; // a driver that throws did not reach its device
            }

            if (reachable)
            {
                breakers.Succeeded(key);
            }
            else
            {
                breakers.Failed(key, BreakerPolicy.Default, "errors.hrm.device.unreachable");
                failed++;
            }
        }

        return failed > 0 ? new(ConnectorOutcomes.Failed, "errors.connector.devices_unreachable")
            : paused > 0 ? new(ConnectorOutcomes.Paused)
            : blocked == devices.Count ? new(ConnectorOutcomes.Blocked)
            : new(ConnectorOutcomes.Ok);
    }

    private sealed record Row(Guid Id, string Name, string Status, int Devices, int Offline, DateTimeOffset? Last);
}
