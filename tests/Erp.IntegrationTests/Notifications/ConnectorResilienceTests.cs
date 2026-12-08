using System.Text.Json;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Notifications;

/// <summary>
/// Slice S1.53b (NFR-16, item 6a): with the mail server down, the business event is handled and its in-app item made at once, the
/// e-mails wait; the sender tries three, its circuit breaker opens, the other e-mails are not touched, later runs send nothing until
/// the pause ends, a failed trial doubles the pause, and when the server is back every e-mail goes out once.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "NFR-03")]
public sealed class ConnectorResilienceTests(TenancyFixture fx) : IAsyncLifetime
{
    private JobRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await JobRig.StartAsync(fx, "cr", Ct);

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private async Task<(Guid Id, string Email)> UserAsync()
    {
        var id = Guid.CreateVersion7();
        var name = "cr" + Guid.NewGuid().ToString("N")[..12];
        await _rig.ExecAsync("""
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@mail.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, Ct, null, id, name, BaselineSeed.SystemUserId);
        return (id, name + "@mail.test");
    }

    private async Task TaskAssignedAsync(Guid recipient)
    {
        var id = Guid.CreateVersion7();
        var payload = new
        {
            instance_id = Guid.CreateVersion7(), task_id = Guid.CreateVersion7(), document_type = "leave.request", document_id = Guid.CreateVersion7(),
            company_id = Guid.CreateVersion7(), requester_user_id = Guid.CreateVersion7(), recipients = new[] { recipient }, outcome = (string?)null, link = "/approvals/t",
        };
        await _rig.ExecAsync("insert into wf.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload) values ($1, $2, 'kernel.workflow.task_assigned', 'test', $1, $3::jsonb)",
            Ct, null, id, _rig.Clock.UtcNow, JsonSerializer.Serialize(payload));
    }

    private Task<long> AttemptsAsync(Guid[] users) =>
        _rig.ScalarAsync<long>("select coalesce(sum(attempts), 0) from ntf.outbound_messages where user_id = any($1) and channel = 'email'", Ct, null, users);

    private Task<long> CountAsync(Guid[] users, string where) =>
#pragma warning disable CA2100 // fixed test SQL
        _rig.ScalarAsync<long>($"select count(*) from ntf.outbound_messages where user_id = any($1) and channel = 'email' and {where}", Ct, null, users);
#pragma warning restore CA2100

    [Fact]
    public async Task S153b_NFR_16_a_mail_server_that_is_down_never_blocks_the_event_pauses_the_sender_with_growing_waits_and_loses_no_email()
    {
        var down = new TestMailServer.Down(); // holds the port, refuses every connection
        var port = down.Port;
        var provider = _rig.Provider(extra: s => TestMailServer.Use(s, port));
        var dispatcher = provider.GetRequiredService<EventDispatcher>();
        var worker = provider.GetRequiredService<JobWorker>();
        var breakers = provider.GetRequiredService<ConnectorBreakers>();
        var key = EmailSendJob.BreakerKey(new MailServer("127.0.0.1", port, "none", null, null, "no-reply@erp.test")); // the relay: every customer on it shares the breaker

        var people = new List<(Guid Id, string Email)>();
        for (var i = 0; i < 6; i++)
        {
            people.Add(await UserAsync());
            await TaskAssignedAsync(people[^1].Id);
        }

        var ids = people.Select(p => p.Id).ToArray();

        // The business side: every event is handled and every in-app item made although no mail server answers.
        foreach (var outcome in await dispatcher.DispatchOnceAsync(_rig.Code, Ct))
        {
            Assert.True(outcome.Error is null, outcome.Error);
        }

        Assert.Equal(6, await _rig.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = any($1)", Ct, null, ids));
        Assert.Equal(6, await CountAsync(ids, "status = 'queued'"));

        async Task SendAsync()
        {
            await _rig.QueueAsync(EmailSendJob.JobCode, ct: Ct);
            await _rig.RunUntilIdleAsync(worker, Ct);
        }

        // First run: three e-mails fail to connect, the breaker opens, the other three are left as they were.
        await SendAsync();
        Assert.Equal(3, await AttemptsAsync(ids));
        Assert.Equal(3, await CountAsync(ids, "attempts = 0"));
        Assert.Equal(6, await CountAsync(ids, "status = 'queued'"));
        Assert.Equal(BreakerState.Open, breakers.View(key).State);
        Assert.Equal(_rig.Clock.UtcNow.AddMinutes(1), breakers.View(key).OpenUntil);
        Assert.NotNull(breakers.View(key).LastError); // the connection failed (reset, not a refusal of one message)

        // While it is open nothing is tried, even messages that are due.
        await SendAsync();
        Assert.Equal(3, await AttemptsAsync(ids));

        // After the pause one trial goes out; it fails and the pause doubles.
        _rig.Clock.Advance(TimeSpan.FromSeconds(61));
        await SendAsync();
        Assert.Equal(4, await AttemptsAsync(ids));
        Assert.Equal(_rig.Clock.UtcNow.AddMinutes(2), breakers.View(key).OpenUntil);
        _rig.Clock.Advance(TimeSpan.FromSeconds(90));
        await SendAsync();
        Assert.Equal(4, await AttemptsAsync(ids));

        // The server comes back: the next trial succeeds, the breaker closes and every e-mail is sent once.
        await down.DisposeAsync();
        await using var mail = new TestMailServer(port);
        _rig.Clock.Advance(TimeSpan.FromMinutes(6)); // past the pause and past every message's own retry wait
        await SendAsync();
        Assert.Equal(BreakerState.Closed, breakers.View(key).State);
        Assert.Equal(6, await CountAsync(ids, "status = 'sent'"));
        foreach (var (_, email) in people)
        {
            Assert.Single(mail.To(email));
        }

        Assert.Equal(0, await CountAsync(ids, "status in ('failed', 'dead')"));
    }
}
