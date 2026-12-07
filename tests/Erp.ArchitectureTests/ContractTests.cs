using System.Reflection;
using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Slice S1.53b (NFR-14, item 6a): the published contracts of the HR module are documented and real. Every public interface of
/// <c>Erp.Hrm.Contracts</c> is named in the contract register (<c>docs/registers/contracts.md</c>) and has at least one concrete
/// implementation in the product. Together with the layer rules (<see cref="LayerReferenceTests"/>: modules reach each other only through
/// contracts and events) and the integration test that every contract is served by a host (<c>HrContractRegistrationTests</c>), this is the
/// contract test of each published HR contract.
/// </summary>
public sealed partial class ContractTests
{
    private static IReadOnlyList<Type> HrContracts { get; } =
        [.. typeof(Erp.Hrm.Contracts.Payroll.IPayRunStages).Assembly.GetExportedTypes().Where(t => t.IsInterface && !t.IsGenericTypeDefinition).OrderBy(t => t.FullName, StringComparer.Ordinal)];

    private static IReadOnlyList<Type> ProductClasses { get; } = LoadProductClasses();

    private static List<Type> LoadProductClasses()
    {
        var types = new List<Type>();
        foreach (var project in ProductAssemblies.Product)
        {
            var path = Path.Combine(AppContext.BaseDirectory, project.Name + ".dll");
            if (!File.Exists(path))
            {
                continue; // a tool not referenced here; the layer tests already demand every product project is
            }

            Type?[] found;
            try
            {
                found = Assembly.Load(AssemblyName.GetAssemblyName(path)).GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                found = e.Types;
            }

            types.AddRange(found.OfType<Type>().Where(t => t is { IsClass: true, IsAbstract: false }));
        }

        return types;
    }

    [Fact]
    public void S153b_NFR_14_the_hr_module_publishes_contracts_and_this_test_sees_them()
    {
        Assert.True(HrContracts.Count >= 30, $"only {HrContracts.Count} HR contract interfaces found");
    }

    [Fact]
    public void S153b_NFR_14_every_published_hr_contract_is_named_in_the_contract_register()
    {
        var register = File.ReadAllText(Path.Combine(RepositoryLayout.Root, "docs", "registers", "contracts.md"));
        var missing = HrContracts.Where(t => !Regex.IsMatch(register, $@"\b{Regex.Escape(t.Name)}\b")).Select(t => t.FullName).ToList();
        Assert.True(missing.Count == 0, "HR contracts missing from docs/registers/contracts.md: " + string.Join(", ", missing));
    }

    [Fact]
    public void S153b_NFR_14_every_published_hr_contract_has_a_concrete_implementation_in_the_product()
    {
        var missing = HrContracts.Where(contract => !ProductClasses.Any(contract.IsAssignableFrom)).Select(t => t.FullName).ToList();
        Assert.True(missing.Count == 0, "HR contracts nobody implements: " + string.Join(", ", missing));
    }
}
