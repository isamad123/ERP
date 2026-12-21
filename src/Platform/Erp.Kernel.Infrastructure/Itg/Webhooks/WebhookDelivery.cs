using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Webhooks;

/// <summary>
/// The consumer <see cref="WebhookCodes.ConsumerName"/> (R-1519): for each catalogue event marked <c>webhook</c> it queues one delivery per active endpoint that
/// subscribed to it, inside the dispatcher's transaction (so a delivery exists exactly when the event was handled). The payload is the event's declared fields only;
/// the catalogue refuses a webhook event with a field above the general class, and the envelope names the event, its id and time, never a person.
/// </summary>
public sealed class WebhookConsumer(NotificationCatalog catalog, IClock clock) : IEventConsumer
{
    public string Name => WebhookCodes.ConsumerName;

    public bool Accepts(string eventType) => catalog.All.Any(s => s.Webhook && s.Source == eventType);

    public async Task HandleAsync(OutboxEvent message, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var c = (NpgsqlConnection)connection;
        var tx = (NpgsqlTransaction)transaction;
        var now = clock.UtcNow;
        foreach (var spec in catalog.ForSource(message.EventType).Where(s => s.Webhook))
        {
            var values = NotificationConsumer.Values(spec, message.Payload);
            if (!NotificationConsumer.Matches(spec, message.Payload, values))
            {
                continue;
            }

            var data = new JsonObject();
            foreach (var field in spec.Fields)
            {
                if (values.TryGetValue(field.Name, out var v))
                {
                    data[field.Name] = JsonNode.Parse(v.GetRawText());
                }
            }

            var envelope = new JsonObject
            {
                ["event"] = spec.Code,
                ["eventId"] = message.Id.ToString(),
                ["occurredAt"] = message.OccurredAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["data"] = data,
            }.ToJsonString();
            var endpoints = await ApiClientService.ReadAsync(c, tx, "select id from itg.webhook_endpoints where status = 'active' and $1 = any(event_codes) order by id", r => r.GetGuid(0), cancellationToken, spec.Code).ConfigureAwait(false);
            foreach (var endpoint in endpoints)
            {
                await WebhookStore.QueueAsync(c, tx, endpoint, message.Id, spec.Code, envelope, null, now, BaselineSeed.SystemUserId, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// The job <see cref="WebhookCodes.SendJob"/> (every minute): sends the deliveries that are due. Each send asks the outbound guard (a test or sandbox copy sends nothing),
/// the host's breaker (a receiver that keeps failing is paused, never tried on every run) and checks the address again; the answer is kept as an attempt row. A failed
/// delivery waits 1, 5, 30 minutes, 2 and 6 hours and then is dead (the dead-letter queue, replayed by a person); an endpoint whose deliveries die ten times in a row
/// is switched off until a person switches it on.
/// </summary>
public sealed class WebhookSendJob : IJobHandler
{
    public const int Batch = 100;

    public string Code => WebhookCodes.SendJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var clock = sp.GetRequiredService<IClock>();
        var transport = sp.GetRequiredService<IWebhookTransport>();
        var guard = sp.GetRequiredService<IOutboundGuard>();
        var breakers = sp.GetRequiredService<ConnectorBreakers>();
        var secrets = sp.GetRequiredService<ISecretStore>();
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var due = await ApiClientService.ReadAsync(c, null, """
            select d.id, d.endpoint_id, d.event_id, d.event_code, d.payload::text, d.attempts, e.url, e.secret_ref, e.status
            from itg.webhook_deliveries d join itg.webhook_endpoints e on e.id = d.endpoint_id
            where d.status = 'pending' and d.next_attempt_at <= $1
            order by d.next_attempt_at, d.id limit $2
            """, r => (Id: r.GetGuid(0), Endpoint: r.GetGuid(1), EventId: r.GetGuid(2), Code: r.GetString(3), Payload: r.GetString(4), Attempts: r.GetInt32(5), Url: r.GetString(6),
                Secret: r.GetString(7), Status: r.GetString(8)), cancellationToken, now, Batch).ConfigureAwait(false);
        int sent = 0, retried = 0, dead = 0, paused = 0;
        foreach (var d in due)
        {
            WebhookSendResult result;
            var key = string.Empty;
            long trial = 0;
            if (d.Status != "active")
            {
                result = new WebhookSendResult(null, "errors.webhook.disabled", 0);
                await FinishAsync(c, d.Id, d.Endpoint, d.Attempts + 1, result, forceDead: true, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                dead++;
                continue;
            }

            if (!WebhookRules.IsAcceptableUrl(d.Url, out var uri))
            {
                await FinishAsync(c, d.Id, d.Endpoint, d.Attempts + 1, new WebhookSendResult(null, WebhookException.UrlInvalid, 0), forceDead: true, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                dead++;
                continue;
            }

            if (guard.IsCopy || !guard.MayReach(OutboundChannels.Webhook, uri!.Host))
            {
                await FinishAsync(c, d.Id, d.Endpoint, d.Attempts + 1, new WebhookSendResult(null, "errors.webhook.blocked_in_copy", 0), forceDead: true, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                dead++;
                continue;
            }

            key = "webhook:" + uri.Host.ToLowerInvariant();
            if (!breakers.MayTry(key, BreakerPolicy.Default, out trial))
            {
                paused++;
                continue;
            }

            var secret = await secrets.GetAsync(d.Secret, cancellationToken).ConfigureAwait(false);
            if (secret is null)
            {
                breakers.NoVerdict(key, trial);
                await FinishAsync(c, d.Id, d.Endpoint, d.Attempts + 1, new WebhookSendResult(null, "errors.webhook.secret_missing", 0), forceDead: false, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                retried++;
                continue;
            }

            var at = clock.UtcNow;
            var stamp = at.ToUnixTimeSeconds();
            var headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [WebhookCodes.SignatureHeader] = WebhookRules.Sign(secret, stamp, d.Payload),
                [WebhookCodes.TimestampHeader] = stamp.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [WebhookCodes.EventHeader] = d.Code,
                [WebhookCodes.DeliveryHeader] = d.Id.ToString(),
            };
            result = await transport.SendAsync(uri, headers, d.Payload, cancellationToken).ConfigureAwait(false);
            if (result.Delivered)
            {
                breakers.Succeeded(key);
                sent++;
            }
            else if (result.HttpStatus is null)
            {
                breakers.Failed(key, BreakerPolicy.Default, result.ErrorKey);
            }
            else
            {
                breakers.NoVerdict(key, trial);
            }

            var state = await FinishAsync(c, d.Id, d.Endpoint, d.Attempts + 1, result, forceDead: false, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            if (state == "dead")
            {
                dead++;
            }
            else if (state == "pending")
            {
                retried++;
            }
        }

        await job.LogAsync("info", $"{sent} webhook(s) delivered, {retried} to try again, {dead} given up, {paused} held back by a paused receiver.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records the attempt and moves the delivery on; returns the delivery's new status.</summary>
    private static async Task<string> FinishAsync(NpgsqlConnection c, Guid deliveryId, Guid endpointId, int attemptNo, WebhookSendResult result, bool forceDead, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var system = BaselineSeed.SystemUserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.webhook_attempts (id, delivery_id, attempt_no, attempted_at, http_status, error_key, duration_ms, created_at, created_by)
            values ($1, $2, $3, $4, $5, $6, $7, $4, $8)
            on conflict (delivery_id, attempt_no) do nothing
            """, ct, Guid.CreateVersion7(now), deliveryId, attemptNo, now, result.HttpStatus, result.ErrorKey, result.DurationMs, system).ConfigureAwait(false);
        string status;
        DateTimeOffset? next = null;
        if (result.Delivered)
        {
            status = "delivered";
        }
        else if (forceDead)
        {
            status = "dead";
        }
        else
        {
            (status, next) = WebhookRules.AfterFailure(attemptNo, now);
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            update itg.webhook_deliveries set status = $2, attempts = $3, next_attempt_at = $4, last_http_status = $5, last_error_key = $6,
                   delivered_at = case when $2 = 'delivered' then $7 else delivered_at end, updated_at = $7, updated_by = $8, row_version = row_version + 1
            where id = $1
            """, ct, deliveryId, status, attemptNo, next, result.HttpStatus, result.ErrorKey ?? (result.Delivered ? null : "errors.webhook.rejected"), now, system).ConfigureAwait(false);
        if (status == "delivered")
        {
            await IdentityDb.ExecuteAsync(c, tx, "update itg.webhook_endpoints set consecutive_failures = 0, last_success_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
                ct, endpointId, now, system).ConfigureAwait(false);
        }
        else
        {
            var dead = status == "dead";
            await IdentityDb.ExecuteAsync(c, tx, """
                update itg.webhook_endpoints set last_failure_at = $2, consecutive_failures = consecutive_failures + $4, updated_at = $2, updated_by = $3, row_version = row_version + 1,
                       status = case when status = 'active' and consecutive_failures + $4 >= $5 then 'disabled' else status end,
                       disabled_reason = case when status = 'active' and consecutive_failures + $4 >= $5 then 'errors.webhook.too_many_failures' else disabled_reason end
                where id = $1
                """, ct, endpointId, now, system, dead ? 1 : 0, WebhookRules.DisableAfterDeadDeliveries).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return status;
    }
}

/// <summary>Registration of the webhook feature in the hosts.</summary>
public static class WebhookRegistration
{
    /// <summary>The manager (both hosts) and the transport.</summary>
    public static IServiceCollection AddKernelWebhooks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWebhookService, WebhookService>();
        services.AddSingleton<IWebhookTransport, HttpWebhookTransport>();
        return services;
    }

    /// <summary>The consumer (the worker host); the sender job is registered with the kernel's job handlers.</summary>
    public static IServiceCollection AddKernelWebhookWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddKernelWebhooks();
        services.AddScoped<IEventConsumer, WebhookConsumer>();
        return services;
    }
}
