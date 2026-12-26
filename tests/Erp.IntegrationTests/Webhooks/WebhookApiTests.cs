using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Webhooks;

/// <summary>The webhook manager API (slice S1.74b, FR-KRN-INT-02, R-1519) through the real pipeline and access engine: permission, validation, the secret shown once, audit, test and replay.</summary>
[Collection(TenancyGroup.Name)]
public sealed class WebhookApiTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/itg/webhooks";
    private const string Event = "workflow.task_assigned";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> ManagerAsync()
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["itg.webhooks.manage"]), null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private static object Body(string? name = null, string url = "https://hooks.example.org/in", string[]? events = null) =>
        new { name = name ?? "Hook " + Guid.NewGuid().ToString("N")[..10], url, eventCodes = events ?? [Event] };

    private async Task<(Guid Id, string Secret)> CreateAsync(Guid by, object? body = null)
    {
        var answer = await _h.PostAsync(by, Base, body ?? Body(), Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return (answer.Json.GetProperty("id").GetGuid(), answer.Text("secret")!);
    }

    [Fact]
    public async Task FR_KRN_INT_02_the_secret_is_shown_once_and_appears_in_no_list_row_or_audit_entry()
    {
        var manager = await ManagerAsync();
        var (id, secret) = await CreateAsync(manager);
        Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);
        foreach (var answer in new[] { await _h.GetAsync(manager, Base, Ct), await _h.GetAsync(manager, $"{Base}/{id}/deliveries", Ct) })
        {
            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.DoesNotContain(secret, answer.Body, StringComparison.Ordinal);
        }

        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from itg.webhook_endpoints where secret_ref like '%' || $1 || '%'", Ct, secret));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'itg.webhook_endpoints' and changes::text like '%' || $1 || '%'", Ct, secret));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'itg.webhook_endpoints' and entity_id = $1 and action = 'create'", Ct, id));
        var options = await _h.GetAsync(manager, $"{Base}/event-options", Ct);
        Assert.Contains(Event, options.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_INT_02_without_the_permission_nothing_is_allowed()
    {
        var plain = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, Base, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, Base, Body(), Ct)).Status);
    }

    [Theory]
    [InlineData("http://hooks.example.org/in", Event)]
    [InlineData("https://10.0.0.5/in", Event)]
    [InlineData("https://localhost/in", Event)]
    [InlineData("https://hooks.example.org/in", "hrm.leave.salary_changed")]
    [InlineData("https://hooks.example.org/in", "")]
    public async Task FR_KRN_INT_02_R_1519_a_private_address_or_an_event_not_marked_webhook_is_refused(string url, string code)
    {
        var manager = await ManagerAsync();
        var answer = await _h.PostAsync(manager, Base, Body(url: url, events: code.Length == 0 ? [] : [code]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
    }

    [Fact]
    public async Task FR_KRN_INT_02_rotate_gives_a_new_secret_once_change_audits_and_a_name_cannot_repeat()
    {
        var manager = await ManagerAsync();
        var name = "Payroll feed " + Guid.NewGuid().ToString("N")[..8];
        var (id, secret) = await CreateAsync(manager, Body(name));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(manager, Base, Body(name), Ct)).Status);
        var rotated = await _h.PostAsync(manager, $"{Base}/{id}/rotate-secret", null, Ct);
        Assert.Equal(HttpStatusCode.OK, rotated.Status);
        Assert.NotEqual(secret, rotated.Text("secret"));
        Assert.Equal(2, rotated.Json.GetProperty("secretVersion").GetInt32());
        var changed = await _h.PatchAsync(manager, $"{Base}/{id}", new { url = "https://other.example.org/in" }, Ct);
        Assert.Equal(HttpStatusCode.OK, changed.Status);
        Assert.Equal("https://other.example.org/in", changed.Text("url"));
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'itg.webhook_endpoints' and entity_id = $1 and action = 'update'", Ct, id));
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'itg.webhook_endpoints' and changes::text like '%' || $1 || '%'", Ct, rotated.Text("secret")!));
    }

    [Fact]
    public async Task FR_KRN_INT_02_a_test_delivery_is_queued_a_disabled_endpoint_refuses_it_and_only_a_dead_delivery_can_be_replayed()
    {
        var manager = await ManagerAsync();
        var (id, _) = await CreateAsync(manager);
        var test = await _h.PostAsync(manager, $"{Base}/{id}/test", null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, test.Status);
        var delivery = test.Json.GetProperty("id").GetGuid();
        Assert.Equal("webhook.test", test.Text("eventCode"));
        // R-2625: the copy of the event's values is sent to the receiver and answered by no generated list or record.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var path in new[] { "/api/itg/webhook-deliveries", $"/api/itg/webhook-deliveries/{delivery}" })
        {
            var read = await _h.GetAsync(admin, path, Ct);
            Assert.True(read.Status == HttpStatusCode.OK, read.Body);
            Assert.DoesNotContain("payload", read.Body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"{Base}/deliveries/{delivery}/replay", null, Ct)).Status);
        await _h.ExecAsync("update itg.webhook_deliveries set status = 'dead', next_attempt_at = null where id = $1", Ct, delivery);
        var replay = await _h.PostAsync(manager, $"{Base}/deliveries/{delivery}/replay", null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, replay.Status);
        Assert.Equal(delivery, replay.Json.GetProperty("replayOfId").GetGuid());
        Assert.Equal("pending", replay.Text("status"));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(manager, $"{Base}/{id}/disable", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(manager, $"{Base}/{id}/test", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(manager, $"{Base}/{id}/enable", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(manager, $"{Base}/deliveries/{delivery}/attempts", Ct)).Status);
    }

    [Fact]
    public async Task FR_KRN_INT_02_another_customers_endpoint_is_not_found()
    {
        var manager = await ManagerAsync();
        var (id, _) = await CreateAsync(manager);
        var other = await _h.ProvisionAsync("whi", Ct);
        var outsider = await _h.UserAsync(Ct, other);
        await _h.AssignAsync(outsider, await _h.RoleAsync(Ct, ["itg.webhooks.manage"], code: other), null, _h.Today.AddDays(-1), null, Ct, other);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(outsider, $"{Base}/{id}/test", null, Ct, other)).Status);
        Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(outsider, Base, Ct, other)).Body, StringComparison.Ordinal);
    }
}
