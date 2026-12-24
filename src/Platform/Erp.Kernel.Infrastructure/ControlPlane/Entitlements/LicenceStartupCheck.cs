using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Entitlements;
using Microsoft.Extensions.Logging;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>
/// The start-up licence check of both hosts (S1.74a-r1, FR-KRN-ENT-07): once the host has started, every served customer's stored licence is verified again
/// (<see cref="StoredLicenceCheck"/>); one that does not verify is logged (customer code and reason only) and recorded once per stored row as the critical
/// security event <c>kernel.licence.unverified</c> with an alert. It never stops the host: requests keep their own per-request licence gate and the worker
/// refuses that customer's licensed jobs.
/// </summary>
public sealed class LicenceStartupCheck(ControlPlaneOptions options, ISecretStore secrets, IClock clock, ILogger<LicenceStartupCheck> logger)
{
    public const string Event = "kernel.licence.unverified";

    /// <summary>The hosts' start-up run (a hosted service of each host calls it once): never throws.</summary>
    public async Task RunOnceAtStartAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Failed(logger, e.GetType().Name);
        }
    }

    /// <summary>Checks every served production database; returns the customers whose licence does not verify.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        foreach (var tenant in (await ServedTenants.ListAsync(options, null, cancellationToken).ConfigureAwait(false)).Where(t => t.IsProduction))
        {
            var problem = await StoredLicenceCheck.ProblemAsync(options, tenant, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            if (problem is null)
            {
                continue;
            }

            problems.Add(tenant.Code);
            Unverified(logger, tenant.Code, problem);
            await RecordAsync(tenant, problem, cancellationToken).ConfigureAwait(false);
        }

        return problems;
    }

    private async Task RecordAsync(ResolvedTenant tenant, string problem, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var row = EntitlementSelection.InForce(tenant.Entitlements, Erp.Kernel.Domain.Entitlements.LicenceStates.Today(now, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone(null)));
        await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.Owner, cancellationToken).ConfigureAwait(false);
        await using var tx = await customer.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var already = await Identity.IdentityDb.ScalarAsync<bool>(customer, tx,
            "select exists (select 1 from aud.security_events where event_type = $1 and details ->> 'entitlement_id' = $2)", cancellationToken, Event, row?.Id.ToString() ?? "-").ConfigureAwait(false);
        if (!already)
        {
            var id = await CustomerLicence.RecordAsync(customer, tx, Event, Erp.Kernel.Infrastructure.Audit.Severities.Critical, new JsonObject
            {
                ["entitlement_id"] = row?.Id.ToString() ?? "-",
                ["version"] = row?.Version,
                ["reason"] = problem,
            }, BaselineSeed.SystemUserId, now, cancellationToken).ConfigureAwait(false);
            await Jobs.OpsAlerts.RaiseAsync(customer, tx, AlertKinds.AuditCritical, $"{AlertKinds.AuditCritical}:{id}", Jobs.OpsAlerts.Critical,
                new { security_event_id = id, event_type = Event, severity = Jobs.OpsAlerts.Critical, occurred_at = now }, null, now, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static readonly Action<ILogger, string, string, Exception?> UnverifiedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, string>(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(7401, nameof(Unverified)), "Licence of customer {Code} does not verify at start: {Reason}. Background work for it is refused until a valid licence is applied.");

    private static void Unverified(ILogger logger, string code, string reason) => UnverifiedMessage(logger, code, reason, null);

    private static readonly Action<ILogger, string, Exception?> FailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string>(LogLevel.Error, new Microsoft.Extensions.Logging.EventId(7402, nameof(Failed)), "The start-up licence check failed with {Error}; it runs again at the next start.");

    private static void Failed(ILogger logger, string error) => FailedMessage(logger, error, null);
}
