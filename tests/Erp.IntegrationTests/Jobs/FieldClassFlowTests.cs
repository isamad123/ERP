using System.Collections.Concurrent;
using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Jobs;

/// <summary>
/// R-3195 (FR-ADM-SEC-05): the classes a customer gave to fields are in force in everything the worker does for that customer, a job, an event and the escalation run, and never in what it does for the next one.
/// Two customers of one worker: the first gave a class, the second none.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FieldClassFlowTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string None = "none";
    private JobRig _rig = null!;
    private string _plain = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string InForce => FieldClassOverlay.Current?.ClassOf("org.branches", "name_i18n") ?? None;

    public async ValueTask InitializeAsync()
    {
        _rig = await JobRig.StartAsync(fx, "fcl", Ct);
        _plain = await _rig.AddCustomerAsync("fcn", Ct);
        await _rig.ExecAsync("""
            insert into cfg.field_classifications (id, resource_type, field_key, field_class, reason, created_at, created_by, updated_at, updated_by)
            values ($1, 'org.branches', 'name_i18n', 'salary', 'TEST', now(), $1, now(), $1)
            """, Ct, _rig.Code, Guid.CreateVersion7());
    }

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    /// <summary>Stands in for the job <c>test.count</c>, waits a moment and notes what is in force before and after.</summary>
    private sealed class Watching : IJobHandler
    {
        public ConcurrentDictionary<Guid, string> Seen { get; } = new();

        public string Code => "test.count";

        public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
        {
            var before = InForce;
            await Task.Delay(20, cancellationToken);
            Seen[job.RunId] = before == InForce ? before : "changed on the way";
        }
    }

    private sealed class Listening : IEventConsumer
    {
        public ConcurrentDictionary<Guid, string> Seen { get; } = new();

        public string Name => "test.classes";

        public bool Accepts(string eventType) => eventType == "test.classes";

        public Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            Seen[message.Id] = InForce;
            return Task.CompletedTask;
        }
    }

    /// <summary>The escalation run reads the time when it starts for a customer.</summary>
    private sealed class Spy(IClock inner) : IClock
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public DateTimeOffset UtcNow
        {
            get
            {
                Seen.Enqueue(InForce);
                return inner.UtcNow;
            }
        }
    }

    [Fact]
    public async Task FR_ADM_SEC_05_R3195_a_job_runs_under_the_classes_of_its_own_customer_whichever_ran_before_it()
    {
        var watching = new Watching();
        var worker = _rig.Worker(slots: 1, perTenant: 1, extra: s =>
        {
            foreach (var d in s.Where(d => d.ServiceType == typeof(IJobHandler) && d.ImplementationInstance is IJobHandler { Code: "test.count" }).ToList())
            {
                s.Remove(d);
            }

            s.AddSingleton<IJobHandler>(watching);
        });
        var expected = new Dictionary<Guid, string>();
        for (var i = 0; i < 3; i++)
        {
            expected[await _rig.QueueAsync("test.count", code: _rig.Code, ct: Ct)] = "salary";
            expected[await _rig.QueueAsync("test.count", code: _plain, ct: Ct)] = None;
        }

        await _rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(expected.OrderBy(e => e.Key), watching.Seen.OrderBy(e => e.Key));
        Assert.Equal(None, InForce); // and nothing is left behind in the flow that ran them
    }

    [Fact]
    public async Task FR_ADM_SEC_05_R3195_an_event_is_handled_and_a_request_escalated_under_the_classes_of_its_own_customer()
    {
        var listening = new Listening();
        var spy = new Spy(_rig.Clock);
        var provider = _rig.Provider(extra: s =>
        {
            s.AddSingleton<IEventConsumer>(listening);
            s.RemoveAll<IClock>();
            s.AddSingleton<IClock>(spy);
        });
        var expected = new Dictionary<Guid, string>();
        foreach (var (code, seen) in new[] { (_rig.Code, "salary"), (_plain, None) })
        {
            var id = Guid.CreateVersion7();
            await _rig.ExecAsync("insert into org.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload) values ($1, $2, 'test.classes', 'test', $1, '{}')", Ct, code, id, _rig.Clock.UtcNow);
            expected[id] = seen;
        }

        var dispatcher = provider.GetRequiredService<EventDispatcher>();
        var runner = new WorkflowEscalationRunner(fx.Options, provider.GetRequiredService<ITenantDataSourceFactory>(), provider.GetRequiredService<ILicenceResolver>(), provider.GetRequiredService<IServiceScopeFactory>());
        foreach (var (code, seen) in new[] { (_rig.Code, "salary"), (_plain, None) })
        {
            Assert.All(await dispatcher.DispatchOnceAsync(code, Ct), o => Assert.Null(o.Error));
            spy.Seen.Clear();
            Assert.All(await runner.RunAsync(code, Ct), o => Assert.True(o.Error is null && o.Skipped is null, o.Error ?? o.Skipped));
            Assert.Contains(seen, spy.Seen);
            if (seen == None)
            {
                Assert.DoesNotContain("salary", spy.Seen);
            }
        }

        Assert.Equal(expected.OrderBy(e => e.Key), listening.Seen.OrderBy(e => e.Key));
        Assert.Equal(None, InForce);
    }
}
