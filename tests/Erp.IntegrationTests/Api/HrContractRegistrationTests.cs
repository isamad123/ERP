using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Api;

/// <summary>
/// Slice S1.53b (NFR-14, item 6a): every published HR contract (a public interface of <c>Erp.Hrm.Contracts</c>) is served by the real
/// hosts: the API host's container or the worker host's container registers it, so a module that asks for it gets the HR implementation and
/// never a missing service at run time. The architecture test <c>ContractTests</c> checks the register and the implementations.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HrContractRegistrationTests(TenancyFixture fx) : IAsyncLifetime
{
    private JobRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _rig = await JobRig.StartAsync(fx, "hc", Ct);

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    /// <summary>Contracts each host must serve; the rest must be served by at least one of the two.</summary>
    private static readonly HashSet<string> BothHosts = new(StringComparer.Ordinal)
    {
        "IPolicyResolver", "IAttendanceEventStore", "IPayRunStages", "IOffCycleRuns", "IContributionLines",
    };

    /// <summary>
    /// Contracts that are a facet of another contract, never asked for on their own: the engine finds them among the served
    /// implementations of the other one (<c>providers.OfType&lt;IPayResultLineRelease&gt;()</c>).
    /// </summary>
    private static readonly Dictionary<string, Type> Facets = new(StringComparer.Ordinal)
    {
        ["IPayResultLineRelease"] = typeof(Erp.Hrm.Contracts.Payroll.IPayInputProvider),
    };

    [Fact]
    public async Task S153b_NFR_14_every_published_hr_contract_is_served_by_the_api_or_the_worker_host()
    {
        var harness = await AccessHarness.ForAsync(fx);
        var api = harness.App.Services.GetRequiredService<IServiceProviderIsService>();
        var worker = _rig.Provider().GetRequiredService<IServiceProviderIsService>();
        var contracts = typeof(Erp.Hrm.Contracts.Payroll.IPayRunStages).Assembly.GetExportedTypes()
            .Where(t => t.IsInterface && !t.IsGenericTypeDefinition).OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
        Assert.NotEmpty(contracts);

        var problems = new List<string>();
        foreach (var contract in contracts)
        {
            var served = Facets.TryGetValue(contract.Name, out var parent) ? parent : contract;
            var inApi = api.IsService(served);
            var inWorker = worker.IsService(served);
            if (!inApi && !inWorker)
            {
                problems.Add(contract.FullName + ": served by neither host");
            }
            else if (BothHosts.Contains(contract.Name) && !(inApi && inWorker))
            {
                problems.Add(contract.FullName + ": must be served by both hosts (api " + inApi + ", worker " + inWorker + ")");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task S153b_R_576_the_worker_host_registered_as_in_production_passes_its_start_up_check()
    {
        // Exactly what Erp.Host.Worker/Program.cs does before it runs (no test module, no overrides): the install test found the worker refusing to start
        // because three document types had no outcome handler in the worker (R-576); the rigs of the other tests add their own registrations and never ran it.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ERP_CONTROL_PLANE"] = fx.WorkerControlPlane, // R-578: the worker's narrow control-plane login
            ["ERP_PLATFORM_ACTOR"] = fx.Admin.Email,
        }).Build();
        var services = new ServiceCollection();
        Erp.Host.Worker.WorkerHost.Configure(services, config, fx.Secrets);
        await using var provider = services.BuildServiceProvider();
        provider.VerifyWorkflow();
    }
}
