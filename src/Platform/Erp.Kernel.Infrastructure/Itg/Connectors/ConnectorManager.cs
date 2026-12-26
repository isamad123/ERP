using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Connectors;

/// <summary>The connector manager (slice S1.74d, FR-ADM-INT-03, R-2077, R-2078): the closed catalogue of what the product ships, what is configured of it, and the health checks.</summary>
public sealed class ConnectorManager(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IEnumerable<IConnectorProvider> providers) : IConnectorManager
{
    private const string EventSelect = """
        select v.catalogue_code, v.connector_id, v.occurred_at, v.outcome, v.error_key, v.requested_by, u.display_name from itg.connector_events v left join iam.users u on u.id = v.requested_by
        """;

    public async Task<IReadOnlyList<ConnectorGroupView>> CatalogueAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(ConnectorPermissions.Read, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var last = (await ApiClientService.ReadAsync(c, null, $"""
            select distinct on (e.catalogue_code, e.connector_id) e.* from ({EventSelect}) e order by e.catalogue_code, e.connector_id, e.occurred_at desc
            """, ReadEvent, cancellationToken).ConfigureAwait(false)).ToDictionary(e => (e.Code, e.ConnectorId));
        var connectors = new List<(string Group, ConnectorView View)>();
        foreach (var p in providers.OrderBy(p => p.Description.Code, StringComparer.Ordinal))
        {
            var d = p.Description;
            var instances = await p.InstancesAsync(cancellationToken).ConfigureAwait(false);
            connectors.Add((d.Group, new ConnectorView(d.Code, "connectors." + d.Code + ".name", d.SetBy, d.ManagePath, d.CanCheck, d.Fields,
                [.. instances.Select(i => new ConnectorInstanceView(i.Id, i.Name, i.Status, i.Values, i.SecretStored, i.LastRunAt, last.GetValueOrDefault((d.Code, i.Id))))])));
        }

        return [.. ConnectorCodes.Groups.Select(g => new ConnectorGroupView(g, "connectors.group." + g, [.. connectors.Where(x => x.Group == g).Select(x => x.View)]))];
    }

    public async Task RequestCheckAsync(string code, Guid? connectorId, CancellationToken cancellationToken)
    {
        await RequireAsync(ConnectorPermissions.Check, cancellationToken).ConfigureAwait(false);
        var provider = await FindAsync(code, connectorId, cancellationToken).ConfigureAwait(false);
        if (!provider.Description.CanCheck)
        {
            throw new ConnectorException(409, ConnectorException.NoCheck);
        }

        var parameters = new JsonObject { ["code"] = provider.Description.Code, ["connectorId"] = connectorId?.ToString() }.ToJsonString();
        var now = clock.UtcNow;
        var run = Guid.CreateVersion7(now);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('itg.connector_events'))", cancellationToken).ConfigureAwait(false);
        if (await IdentityDb.ScalarAsync<bool>(c, tx, """
            select exists (select 1 from job.runs r join job.definitions d on d.id = r.definition_id where d.code = $1 and r.status in ('queued', 'running') and r.parameters = $2::jsonb)
            """, cancellationToken, ConnectorCodes.CheckJob, parameters).ConfigureAwait(false))
        {
            throw new ConnectorException(409, ConnectorException.CheckWaiting); // one check of a connector at a time, however often the button is pressed
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            insert into job.runs (id, definition_id, company_id, status, priority, attempt, parameters, requested_by, actor_user_id, created_at, created_by, updated_at, updated_by, row_version)
            select $1, d.id, null, 'queued', d.priority, 0, $2, $3, $3, $4, $3, $4, $3, 1 from job.definitions d where d.code = $5
            """, cancellationToken, run, new JsonPayload(parameters), actor.UserId, now, ConnectorCodes.CheckJob).ConfigureAwait(false);
        await JobStore.RaiseAsync(c, tx, JobEvents.RunRequested, "job.run", run, now, new { run_id = run, code = ConnectorCodes.CheckJob, company_id = (Guid?)null, by = actor.UserId }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ConnectorEventView>> EventsAsync(string code, Guid? connectorId, int limit, CancellationToken cancellationToken)
    {
        await RequireAsync(ConnectorPermissions.Read, cancellationToken).ConfigureAwait(false);
        var provider = await FindAsync(code, connectorId, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, EventSelect + " where v.catalogue_code = $1 and v.connector_id is not distinct from $2::uuid order by v.occurred_at desc, v.id desc limit $3", ReadEvent, cancellationToken,
            provider.Description.Code, connectorId, Math.Clamp(limit <= 0 ? 50 : limit, 1, 200)).ConfigureAwait(false);
    }

    private async Task<IConnectorProvider> FindAsync(string code, Guid? connectorId, CancellationToken ct)
    {
        var provider = providers.SingleOrDefault(p => string.Equals(p.Description.Code, code, StringComparison.Ordinal));
        return provider is not null && (await provider.InstancesAsync(ct).ConfigureAwait(false)).Any(i => i.Id == connectorId) ? provider : throw new ConnectorException(404, ConnectorException.NotFound);
    }

    private async Task RequireAsync(string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            throw new ConnectorException(403, "errors.access.forbidden");
        }
    }

    private static ConnectorEventView ReadEvent(NpgsqlDataReader r) => new(r.GetString(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetGuid(5),
        r.IsDBNull(6) ? null : r.GetString(6));
}

/// <summary>The job <see cref="ConnectorCodes.CheckJob"/>: one health check, as the person who asked, in the worker, so the breakers it reads are those of the real sends (R-2078). Every check is one row of the log.</summary>
public sealed class ConnectorCheckJob : IJobHandler
{
    public string Code => ConnectorCodes.CheckJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var p = job.Parameters;
        var code = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("code", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        Guid? id = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("connectorId", out var i) && i.ValueKind == JsonValueKind.String && i.TryGetGuid(out var g) ? g : null;
        var sp = job.Services;
        var provider = sp.GetServices<IConnectorProvider>().SingleOrDefault(x => string.Equals(x.Description.Code, code, StringComparison.Ordinal) && x.Description.CanCheck);
        if (provider is null || !await sp.GetRequiredService<IPermissionChecker>().HasPermissionAsync(ConnectorPermissions.Check, cancellationToken).ConfigureAwait(false)
            || !(await provider.InstancesAsync(cancellationToken).ConfigureAwait(false)).Any(x => x.Id == id))
        {
            await job.LogAsync("warning", "There is no such connector, or its check is not allowed; nothing done.", cancellationToken).ConfigureAwait(false);
            return;
        }

        ConnectorCheckResult result;
        try
        {
            result = await provider.CheckAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            result = new ConnectorCheckResult(ConnectorOutcomes.Failed, "errors.connector.check_failed"); // the type only: a message may carry an address
            await job.LogAsync("warning", "The check stopped: " + e.GetType().Name, cancellationToken).ConfigureAwait(false);
        }

        var now = sp.GetRequiredService<IClock>().UtcNow;
        await using var c = await KernelJobs.OpenAsync(job, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, null, """
            insert into itg.connector_events (id, catalogue_code, connector_id, occurred_at, outcome, error_key, requested_by, created_at, created_by) values ($1, $2, $3, $4, $5, $6, $7, $4, $7)
            """, cancellationToken, Guid.CreateVersion7(now), provider.Description.Code, id, now, result.Outcome, result.ErrorKey, sp.GetRequiredService<ICurrentActor>().UserId).ConfigureAwait(false);
        await job.LogAsync("info", $"{provider.Description.Code}: {result.Outcome}", cancellationToken).ConfigureAwait(false);
    }
}
