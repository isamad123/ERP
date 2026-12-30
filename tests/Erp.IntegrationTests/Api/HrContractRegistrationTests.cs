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

    /// <summary>
    /// S1.93 (CR-219, R-2841; GHR-06): an amount in an approval request is class salary, and exactly one rule says who else reads it (the API host serves the pages). No rule: nobody but the decider and the
    /// maker would ever see it; no class: everybody who sees the request would.
    /// </summary>
    [Fact]
    public async Task S193_GHR_06_every_amount_in_an_approval_request_has_its_class_and_one_rule_for_who_reads_it()
    {
        var harness = await AccessHarness.ForAsync(fx);
        await using var scope = harness.App.Services.CreateAsyncScope();
        await using (var cp = new Npgsql.NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(TestContext.Current.CancellationToken);
            var tenant = (await Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, harness.Code, TestContext.Current.CancellationToken))!;
            var source = await harness.App.Services.GetRequiredService<Erp.Kernel.Application.ControlPlane.Tenancy.ITenantDataSourceFactory>().GetAsync(tenant, TestContext.Current.CancellationToken);
            scope.ServiceProvider.GetRequiredService<Erp.Kernel.Application.ControlPlane.Tenancy.TenantContext>()
                .Bind(tenant, Erp.BuildingBlocks.Application.Tenancy.TenantAccessMode.Full, source);
        }

        var types = scope.ServiceProvider.GetRequiredService<Erp.Kernel.Infrastructure.Workflow.WorkflowCatalog>().All.Where(t => t.Module != "test").ToList();
        var open = types.SelectMany(t => t.Fields.Where(f => f.Type == Erp.Kernel.Domain.Workflow.FieldTypes.Money && f.FieldClass != "salary").Select(f => t.Code + "." + f.Name)).ToList();
        Assert.True(open.Count == 0, "money without class salary: " + string.Join(", ", open));
        var amounts = types.Where(t => t.Fields.Any(f => f.FieldClass == "salary")).Select(t => t.Code).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["hrm.loan_application", "hrm.pay_run", "hrm.settlement_writeoff"], amounts);
        // R-3252: these hold values without a class of the product's own, which a customer may raise to pay; each has its rule too.
        string[] mayBeRaised = ["hrm.leave_cancellation", "hrm.leave_request", "hrm.requisition"];
        var rules = scope.ServiceProvider.GetServices<Erp.Kernel.Contracts.Workflow.IWorkflowAmountAccess>().Select(r => r.DocumentType).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(amounts.Concat(mayBeRaised).Order(StringComparer.Ordinal), rules);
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

    [Fact]
    public void S186_FR_KRN_INT_03_every_module_import_can_be_made_in_the_worker_host()
    {
        // The engine asks for all module writers at once, so one that lacks a service in the worker would stop every module's import, not only its own (found by S1.86's import test).
        var services = WorkerServices();
        var writers = services.Where(d => d.ServiceType == typeof(Erp.Kernel.Contracts.Itg.IModuleImportWriter)).Select(d => d.ImplementationType!).ToList();
        Assert.Contains(writers, w => w.Name == "PayInputImportWriter");
        MissingInTheWorker(services, writers);
    }

    [Fact]
    public void G19_R_3370_FR_ADM_DAT_09_the_worker_can_ask_the_record_of_every_kind_of_file_that_may_leave_in_a_copy()
    {
        // The copy of all data asks the owner of each file; one the worker does not know would leave its files out of every copy.
        var services = WorkerServices();
        var owners = services.Where(d => d.ServiceType == typeof(Erp.Kernel.Contracts.Documents.IAttachmentOwner)).Select(d => d.ImplementationType!).ToList();
        var known = owners.Select(o => ((Erp.Kernel.Contracts.Documents.IAttachmentOwner)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(o)).OwnerType).ToHashSet(StringComparer.Ordinal);
        var missing = Erp.Kernel.Application.Itg.PortableExportRules.FileOwnersIn.Except(known, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Register these file owners in the worker host (CopiedFileOwners): " + string.Join(", ", missing));
        MissingInTheWorker(services, [.. owners, .. services.Where(d => d.ServiceType == typeof(Erp.Hrm.Application.Checklists.IChecklistService)).Select(d => d.ImplementationType!)]); // the owner of a checklist's files asks for it by hand
    }

    private ServiceCollection WorkerServices()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ERP_CONTROL_PLANE"] = fx.WorkerControlPlane, ["ERP_PLATFORM_ACTOR"] = fx.Admin.Email }).Build();
        var services = new ServiceCollection();
        Erp.Host.Worker.WorkerHost.Configure(services, config, fx.Secrets);
        return services;
    }

    /// <summary>Fails with every service these classes, or what they use, ask for and the worker host does not have.</summary>
    private static void MissingInTheWorker(ServiceCollection services, IReadOnlyList<Type> roots)
    {
        using var provider = services.BuildServiceProvider();
        var known = provider.GetRequiredService<IServiceProviderIsService>();
        var problems = new List<string>();
        var seen = new HashSet<Type>();
        void Walk(Type type, string path)
        {
            if (!seen.Add(type) || type.Namespace?.StartsWith("Erp.", StringComparison.Ordinal) != true)
            {
                return;
            }

            foreach (var parameter in type.GetConstructors().Concat(type.GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)).OrderByDescending(c => c.GetParameters().Length).First().GetParameters())
            {
                var here = path + " > " + parameter.ParameterType.Name;
                if (!known.IsService(parameter.ParameterType))
                {
                    if (!parameter.HasDefaultValue)
                    {
                        problems.Add(here);
                    }

                    continue;
                }

                foreach (var next in services.Where(d => d.ServiceType == parameter.ParameterType && !d.IsKeyedService && d.ImplementationType is not null).Select(d => d.ImplementationType!))
                {
                    Walk(next, here);
                }
            }
        }

        foreach (var root in roots)
        {
            Walk(root, root.Name);
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }
}
