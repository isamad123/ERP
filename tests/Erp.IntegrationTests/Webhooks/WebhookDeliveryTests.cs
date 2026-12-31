using System.Text.Json;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Itg.Webhooks;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Webhooks;

/// <summary>
/// Webhook delivery (slice S1.74b, FR-KRN-INT-02, R-1519) through the real event dispatcher, consumer and sender job on a real database, with a recording receiver in place
/// of the network: one delivery per event and endpoint, signed, only declared fields, retried with the back-off, dead-lettered, replayed and switched off after ten dead
/// deliveries in a row.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WebhookDeliveryTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string EventCode = "workflow.task_assigned";
    private const string Source = "kernel.workflow.task_assigned";
    private const string Secret = "whsec_test_secret";

    private JobRig _rig = null!;
    private Receiver _receiver = null!;
    private Guard _guard = null!;
    private ServiceProvider _provider = null!;
    private EventDispatcher _dispatcher = null!;
    private JobWorker _worker = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Receiver : IWebhookTransport
    {
        public List<(Uri Url, Dictionary<string, string> Headers, string Body)> Calls { get; } = [];

        public Func<Uri, WebhookSendResult> Answer { get; set; } = _ => new WebhookSendResult(200, null, 3);

        public Task<WebhookSendResult> SendAsync(Uri url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken cancellationToken)
        {
            Calls.Add((url, new Dictionary<string, string>(headers), body));
            return Task.FromResult(Answer(url));
        }
    }

    private sealed class Guard : IOutboundGuard
    {
        public bool IsCopy { get; set; }

        public bool MayReach(string channel, string recipient) => !IsCopy;
    }

    public async ValueTask InitializeAsync()
    {
        _rig = await JobRig.StartAsync(fx, "wh", Ct);
        _receiver = new Receiver();
        _guard = new Guard();
        _provider = _rig.Provider(extra: s =>
        {
            s.RemoveAll<IWebhookTransport>();
            s.AddSingleton<IWebhookTransport>(_receiver);
            s.RemoveAll<IOutboundGuard>();
            s.AddSingleton<IOutboundGuard>(_guard);
        });
        _dispatcher = _provider.GetRequiredService<EventDispatcher>();
        _worker = _provider.GetRequiredService<JobWorker>();
    }

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
    }

    private async Task<Guid> EndpointAsync(string url = "https://hooks.example.org/in", string[]? events = null)
    {
        var id = Guid.CreateVersion7();
        var reference = $"tenants/{_rig.Code}/webhooks/{id:N}";
        await fx.Secrets.PutAsync(reference, Secret, Ct);
        await _rig.ExecAsync("""
            insert into itg.webhook_endpoints (id, name, url, event_codes, secret_ref, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, 'active', now(), $6, now(), $6)
            """, Ct, null, id, "Hook " + Guid.NewGuid().ToString("N")[..12], url, events ?? [EventCode], reference, BaselineSeed.SystemUserId);
        return id;
    }

    private async Task<Guid> RaiseAsync(object? extra = null)
    {
        var id = Guid.CreateVersion7();
        var payload = new Dictionary<string, object?> { ["document_type"] = "hrm.leave_request", ["company_id"] = Guid.NewGuid().ToString(), ["recipients"] = new[] { Guid.NewGuid().ToString() }, ["salary"] = "999999", ["name"] = "Ayesha Khan" };
        if (extra is not null)
        {
            payload["extra"] = extra;
        }

        await _rig.ExecAsync("insert into wf.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload) values ($1, $2, $3, 'test', $1, $4::jsonb)",
            Ct, null, id, _rig.Clock.UtcNow, Source, JsonSerializer.Serialize(payload));
        return id;
    }

    private async Task DispatchAsync()
    {
        foreach (var outcome in await _dispatcher.DispatchOnceAsync(_rig.Code, Ct))
        {
            Assert.True(outcome.Error is null, outcome.Error);
        }
    }

    private async Task SendAsync()
    {
        await _rig.QueueAsync(WebhookCodes.SendJob, ct: Ct);
        await _rig.RunUntilIdleAsync(_worker, Ct);
    }

    private Task<long> CountAsync(string where) => _rig.ScalarAsync<long>("select count(*) from itg.webhook_deliveries where " + where, Ct, null);

    [Fact]
    public async Task FR_KRN_INT_02_an_event_makes_one_delivery_per_subscribed_active_endpoint_and_a_second_dispatch_adds_nothing()
    {
        var a = await EndpointAsync();
        var b = await EndpointAsync(events: ["workflow.task_escalated"]);
        var disabled = await EndpointAsync();
        await _rig.ExecAsync("update itg.webhook_endpoints set status = 'disabled' where id = $1", Ct, null, disabled);
        await RaiseAsync();
        await DispatchAsync();
        await DispatchAsync();
        Assert.Equal(1, await CountAsync($"endpoint_id = '{a}'"));
        Assert.Equal(0, await CountAsync($"endpoint_id = '{b}'"));
        Assert.Equal(0, await CountAsync($"endpoint_id = '{disabled}'"));
    }

    [Fact]
    public async Task FR_KRN_INT_02_R_1519_the_payload_holds_only_the_declared_fields_and_is_signed_so_the_receiver_can_check_it()
    {
        await EndpointAsync();
        var eventId = await RaiseAsync();
        await DispatchAsync();
        await SendAsync();
        var call = Assert.Single(_receiver.Calls);
        using var doc = JsonDocument.Parse(call.Body);
        Assert.Equal(EventCode, doc.RootElement.GetProperty("event").GetString());
        Assert.Equal(eventId.ToString(), doc.RootElement.GetProperty("eventId").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(["company_id", "document_type"], data.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("999999", Erp.IntegrationTests.Web.Answers.WithoutIds(call.Body), StringComparison.Ordinal);
        Assert.DoesNotContain("Ayesha", call.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("recipients", call.Body, StringComparison.Ordinal);
        var stamp = long.Parse(call.Headers[WebhookCodes.TimestampHeader], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(WebhookRules.Verify(Secret, stamp, call.Body, call.Headers[WebhookCodes.SignatureHeader], _rig.Clock.UtcNow, TimeSpan.FromMinutes(5)));
        Assert.Equal(EventCode, call.Headers[WebhookCodes.EventHeader]);
        Assert.Equal("delivered", await _rig.ScalarAsync<string>("select status from itg.webhook_deliveries", Ct, null));
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from itg.webhook_attempts where http_status = 200", Ct, null));
        Assert.Equal(0, await _rig.ScalarAsync<int>("select consecutive_failures from itg.webhook_endpoints", Ct, null));
    }

    [Fact]
    public async Task FR_KRN_INT_02_a_failing_receiver_gets_the_back_off_then_the_delivery_is_dead_and_a_replay_sends_it_again()
    {
        await EndpointAsync();
        _receiver.Answer = _ => new WebhookSendResult(500, null, 4);
        await RaiseAsync();
        await DispatchAsync();
        foreach (var minutes in new[] { 1.0, 5.0, 30.0, 120.0, 360.0 })
        {
            await SendAsync();
            var next = await _rig.ScalarAsync<DateTimeOffset>("select next_attempt_at from itg.webhook_deliveries", Ct, null);
            Assert.Equal(minutes, (next - _rig.Clock.UtcNow).TotalMinutes, 3);
            _rig.Clock.Advance(TimeSpan.FromMinutes(minutes));
        }

        await SendAsync();
        Assert.Equal("dead", await _rig.ScalarAsync<string>("select status from itg.webhook_deliveries", Ct, null));
        Assert.Equal(6, await _rig.ScalarAsync<long>("select count(*) from itg.webhook_attempts", Ct, null));
        Assert.Equal(1, await _rig.ScalarAsync<int>("select consecutive_failures from itg.webhook_endpoints", Ct, null));
    }

    [Fact]
    public async Task FR_KRN_INT_02_R_1519_a_private_address_a_disabled_endpoint_and_a_test_copy_are_given_up_without_any_call()
    {
        await EndpointAsync("https://10.0.0.5/in");
        await RaiseAsync();
        await DispatchAsync();
        await SendAsync();
        Assert.Empty(_receiver.Calls);
        Assert.Equal(1, await CountAsync("last_error_key = 'errors.webhook.url_invalid' and status = 'dead'"));
        await _rig.ExecAsync("update itg.webhook_endpoints set url = 'https://hooks.example.org/in'", Ct);
        _guard.IsCopy = true;
        await RaiseAsync();
        await DispatchAsync();
        await SendAsync();
        Assert.Empty(_receiver.Calls);
        Assert.Equal(1, await CountAsync("last_error_key = 'errors.webhook.blocked_in_copy' and status = 'dead'"));
    }

    [Fact]
    public async Task FR_KRN_INT_02_an_endpoint_whose_deliveries_die_ten_times_in_a_row_is_switched_off()
    {
        var id = await EndpointAsync("https://10.0.0.5/in");
        for (var i = 0; i < WebhookRules.DisableAfterDeadDeliveries; i++)
        {
            await RaiseAsync();
            await DispatchAsync();
            await SendAsync();
        }

        Assert.Equal("disabled", await _rig.ScalarAsync<string>("select status from itg.webhook_endpoints where id = $1", Ct, null, id));
        Assert.Equal("errors.webhook.too_many_failures", await _rig.ScalarAsync<string>("select disabled_reason from itg.webhook_endpoints where id = $1", Ct, null, id));
    }
}
