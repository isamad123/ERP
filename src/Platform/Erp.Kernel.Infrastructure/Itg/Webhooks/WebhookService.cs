using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Webhooks;

/// <summary>
/// The webhook manager (slice S1.74b, FR-KRN-INT-02, R-1519, R-1590 to R-1594): endpoints a customer's administrator registers to receive signed notices of catalogue
/// events marked <c>webhook</c>. The signing secret is made here, kept only in the secret store (the row holds its reference) and shown once, at creation and at
/// rotation. Every change writes a change-log entry that names no secret. Switching an endpoint on or off, testing it and replaying a dead delivery are
/// <see cref="WebhookPermissions.Manage"/>; reading is the generated read permissions of the three tables.
/// </summary>
public sealed class WebhookService(
    ITenantConnectionProvider tenant,
    ITenantContext tenantContext,
    ISecretStore secrets,
    IClock clock,
    ICurrentActor actor,
    IAuditContext audit,
    IPermissionChecker permissions,
    NotificationCatalog catalog) : IWebhookService
{
    private const string Select = """
        select id, name, url, event_codes, status, secret_version, consecutive_failures, disabled_reason, last_success_at, last_failure_at, created_at
        from itg.webhook_endpoints
        """;

    public async Task<IReadOnlyList<WebhookEventOption>> EventOptionsAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        return [.. catalog.All.Where(s => s.Webhook).OrderBy(s => s.Code, StringComparer.Ordinal).Select(s => new WebhookEventOption(s.Code, [.. s.Fields.Select(f => f.Name)]))];
    }

    public async Task<IReadOnlyList<WebhookEndpointView>> ListAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, Select + " order by created_at desc, id desc", ReadView, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WebhookSecret> CreateAsync(WebhookCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var (name, url, events) = Validate(request.Name, request.Url, request.EventCodes);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var secret = WebhookRules.NewSecret();
        var reference = Reference(id);
        await secrets.PutAsync(reference, secret, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into itg.webhook_endpoints (id, name, url, event_codes, secret_ref, secret_version, consecutive_failures, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, 1, 0, 'active', $6, $7, $6, $7, 1)
                """, cancellationToken, id, name, url, events, reference, now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new WebhookException(409, WebhookException.Duplicate);
        }

        await LogAsync(c, tx, id, "create", [("name", null, name), ("url", null, url), ("event_codes", null, string.Join(",", events)), ("secret", null, "set")], now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new WebhookSecret(id, secret, 1);
    }

    public async Task<WebhookEndpointView> ChangeAsync(Guid id, WebhookChangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = await FindAsync(c, tx, id, true, cancellationToken).ConfigureAwait(false);
        var (name, url, events) = Validate(request.Name ?? current.Name, request.Url ?? current.Url, request.EventCodes ?? current.EventCodes);
        var changes = new List<(string, object?, object?)>();
        if (name != current.Name)
        {
            changes.Add(("name", current.Name, name));
        }

        if (url != current.Url)
        {
            changes.Add(("url", current.Url, url));
        }

        if (!events.SequenceEqual(current.EventCodes, StringComparer.Ordinal))
        {
            changes.Add(("event_codes", string.Join(",", current.EventCodes), string.Join(",", events)));
        }

        if (changes.Count > 0)
        {
            try
            {
                await IdentityDb.ExecuteAsync(c, tx, "update itg.webhook_endpoints set name = $2, url = $3, event_codes = $4, updated_at = $5, updated_by = $6, row_version = row_version + 1 where id = $1",
                    cancellationToken, id, name, url, events, now, actor.UserId).ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new WebhookException(409, WebhookException.Duplicate);
            }

            await LogAsync(c, tx, id, "update", changes, now, cancellationToken).ConfigureAwait(false);
        }

        var view = await FindAsync(c, tx, id, false, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<WebhookSecret> RotateSecretAsync(Guid id, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = await FindAsync(c, tx, id, true, cancellationToken).ConfigureAwait(false);
        var secret = WebhookRules.NewSecret();
        await secrets.PutAsync(Reference(id), secret, cancellationToken).ConfigureAwait(false);
        var version = current.SecretVersion + 1;
        await IdentityDb.ExecuteAsync(c, tx, "update itg.webhook_endpoints set secret_version = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
            cancellationToken, id, version, now, actor.UserId).ConfigureAwait(false);
        await LogAsync(c, tx, id, "update", [("secret", "set", "rotated"), ("secret_version", current.SecretVersion, version)], now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new WebhookSecret(id, secret, version);
    }

    public Task<WebhookEndpointView> EnableAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, true, cancellationToken);

    public Task<WebhookEndpointView> DisableAsync(Guid id, CancellationToken cancellationToken) => SwitchAsync(id, false, cancellationToken);

    private async Task<WebhookEndpointView> SwitchAsync(Guid id, bool on, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = await FindAsync(c, tx, id, true, cancellationToken).ConfigureAwait(false);
        var status = on ? "active" : "disabled";
        if (current.Status != status)
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                update itg.webhook_endpoints set status = $2, consecutive_failures = 0, disabled_reason = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
                """, cancellationToken, id, status, on ? null : "errors.webhook.disabled_by_person", now, actor.UserId).ConfigureAwait(false);
            await LogAsync(c, tx, id, "update", [("status", current.Status, status)], now, cancellationToken).ConfigureAwait(false);
        }

        var view = await FindAsync(c, tx, id, false, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    public async Task<WebhookDeliveryView> TestAsync(Guid id, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var endpoint = await FindAsync(c, tx, id, true, cancellationToken).ConfigureAwait(false);
        if (endpoint.Status != "active")
        {
            throw new WebhookException(400, WebhookException.Disabled);
        }

        var eventId = Guid.CreateVersion7(now);
        var delivery = await WebhookStore.QueueAsync(c, tx, id, eventId, WebhookCodes.TestEvent, "{}", null, now, actor.UserId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return delivery;
    }

    public async Task<IReadOnlyList<WebhookDeliveryView>> DeliveriesAsync(Guid endpointId, string? status, int limit, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await FindAsync(c, null, endpointId, false, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, WebhookStore.SelectDelivery + " where endpoint_id = $1 and ($2::text is null or status = $2) order by created_at desc, id desc limit $3",
            WebhookStore.ReadDelivery, cancellationToken, endpointId, status, Math.Clamp(limit, 1, 200)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WebhookAttemptView>> AttemptsAsync(Guid deliveryId, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        if (await IdentityDb.ScalarAsync<Guid?>(c, null, "select id from itg.webhook_deliveries where id = $1", cancellationToken, deliveryId).ConfigureAwait(false) is null)
        {
            throw new WebhookException(404, WebhookException.NotFound);
        }

        return await ApiClientService.ReadAsync(c, null, "select attempt_no, attempted_at, http_status, error_key, duration_ms from itg.webhook_attempts where delivery_id = $1 order by attempt_no",
            r => new WebhookAttemptView(r.GetInt32(0), r.GetFieldValue<DateTimeOffset>(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4)),
            cancellationToken, deliveryId).ConfigureAwait(false);
    }

    public async Task<WebhookDeliveryView> ReplayAsync(Guid deliveryId, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var dead = (await ApiClientService.ReadAsync(c, tx, "select endpoint_id, event_code, payload::text, status from itg.webhook_deliveries where id = $1 for update",
            r => (Endpoint: r.GetGuid(0), Code: r.GetString(1), Payload: r.GetString(2), Status: r.GetString(3)), cancellationToken, deliveryId).ConfigureAwait(false)).SingleOrDefault();
        if (dead.Payload is null)
        {
            throw new WebhookException(404, WebhookException.NotFound);
        }

        if (dead.Status != "dead")
        {
            throw new WebhookException(400, WebhookException.NotDead);
        }

        var endpoint = await FindAsync(c, tx, dead.Endpoint, true, cancellationToken).ConfigureAwait(false);
        if (endpoint.Status != "active")
        {
            throw new WebhookException(400, WebhookException.Disabled);
        }

        // A replay is a new delivery of the same event with a new event id (the unique key is endpoint and event), naming the dead one.
        var delivery = await WebhookStore.QueueAsync(c, tx, dead.Endpoint, Guid.CreateVersion7(now), dead.Code, dead.Payload, deliveryId, now, actor.UserId, cancellationToken).ConfigureAwait(false);
        await LogAsync(c, tx, dead.Endpoint, "update", [("replay_of", null, deliveryId.ToString())], now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return delivery;
    }

    public string Reference(Guid id) => $"tenants/{tenantContext.TenantCode}/webhooks/{id:N}";

    private (string Name, string Url, string[] Events) Validate(string? name, string? url, IReadOnlyList<string>? events)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length is < 1 or > WebhookRules.MaxNameLength)
        {
            throw new WebhookException(400, WebhookException.NameInvalid);
        }

        if (!WebhookRules.IsAcceptableUrl(url, out var uri))
        {
            throw new WebhookException(400, WebhookException.UrlInvalid);
        }

        var allowed = catalog.All.Where(s => s.Webhook).Select(s => s.Code).ToHashSet(StringComparer.Ordinal);
        var list = (events ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (list.Length is < 1 or > WebhookRules.MaxEvents || list.Any(e => !allowed.Contains(e)))
        {
            throw new WebhookException(400, WebhookException.EventsInvalid);
        }

        return (trimmed, uri!.GetLeftPart(UriPartial.Query), list);
    }

    private async Task RequireAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(WebhookPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            throw new WebhookException(403, "errors.access.forbidden");
        }
    }

    private static async Task<WebhookEndpointView> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, bool forUpdate, CancellationToken ct) =>
        (await ApiClientService.ReadAsync(c, tx, Select + " where id = $1" + (forUpdate ? " for update" : string.Empty), ReadView, ct, id).ConfigureAwait(false)).SingleOrDefault()
            ?? throw new WebhookException(404, WebhookException.NotFound);

    private static WebhookEndpointView ReadView(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetFieldValue<string[]>(3), r.GetString(4), r.GetInt32(5), r.GetInt32(6),
        r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.GetFieldValue<DateTimeOffset>(10));

    private Task<int> LogAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, string action, IReadOnlyList<(string Field, object? Before, object? After)> changes, DateTimeOffset now, CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var (field, before, after) in changes)
        {
            var node = new JsonObject { ["field"] = field };
            if (before is not null)
            {
                node["before"] = JsonSerializer.SerializeToNode(before);
            }

            node["after"] = after is null ? null : JsonSerializer.SerializeToNode(after);
            array.Add(node);
        }

        return AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, actor.UserId, audit.ActorKind, WebhookCodes.Table, id, null, action, array, null, audit.CorrelationId, audit.IpAddress, audit.Source, actor.UserId)], ct);
    }
}

/// <summary>The SQL shared by the service, the consumer and the sender.</summary>
internal static class WebhookStore
{
    public const string SelectDelivery = "select id, endpoint_id, event_id, event_code, status, attempts, next_attempt_at, last_http_status, last_error_key, delivered_at, replay_of_id, created_at from itg.webhook_deliveries";

    public static WebhookDeliveryView ReadDelivery(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetInt32(5),
        r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8),
        r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.IsDBNull(10) ? null : r.GetGuid(10), r.GetFieldValue<DateTimeOffset>(11));

    /// <summary>Queues a delivery due now; the same event for the same endpoint is queued once (the unique key), so a second dispatch of an event adds nothing.</summary>
    public static async Task<WebhookDeliveryView> QueueAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid endpointId, Guid eventId, string eventCode, string payloadJson, Guid? replayOf,
        DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.webhook_deliveries (id, endpoint_id, event_id, event_code, payload, status, attempts, next_attempt_at, replay_of_id, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'pending', 0, $6, $7, $6, $8, $6, $8, 1)
            on conflict (endpoint_id, event_id) do nothing
            """, ct, id, endpointId, eventId, eventCode, new JsonPayload(payloadJson), now, replayOf, by).ConfigureAwait(false);
        return (await ApiClientService.ReadAsync(c, tx, SelectDelivery + " where endpoint_id = $1 and event_id = $2", ReadDelivery, ct, endpointId, eventId).ConfigureAwait(false)).Single();
    }
}
