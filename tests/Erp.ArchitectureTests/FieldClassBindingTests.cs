using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// R-3195 (FR-ADM-SEC-05): whoever binds a customer puts its field classes in force in the same method, straight from <c>FieldClassesOfCustomerAsync</c>. A helper that did it for its callers had no effect: the
/// value ends with the method that sets it, so the worker made files without the customer's classes.
/// </summary>
public sealed partial class FieldClassBindingTests
{
    /// <summary>Binds a customer and sets no classes, with the reason.</summary>
    private static readonly Dictionary<string, string> WithoutClasses = new(StringComparer.Ordinal)
    {
        ["ImportJobs.cs"] = "a second scope for the same customer inside a job: the classes of the job are in force",
        ["AuditArchiveOperator.cs"] = "removes a month of the audit log; reads no field through the field rules",
    };

    [GeneratedRegex(@"FieldClassOverlay\.Current\s*=(?!=)\s*(?<value>[^;]*);", RegexOptions.CultureInvariant)]
    private static partial Regex Assigned();

    [GeneratedRegex(@"TenantContext\)?\)?!?\)?(?:>\(\))?\.Bind\(|\bcontext\.Bind\((?=tenant)", RegexOptions.CultureInvariant)]
    private static partial Regex Bound();

    private static List<(string Name, string Text)> Sources() =>
        [.. Directory.EnumerateFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories).Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin")).Select(f => (Path.GetFileName(f), string.Join('\n', File.ReadLines(f).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)))))];

    [Fact]
    public void FR_ADM_SEC_05_R3195_every_place_that_binds_a_customer_puts_its_field_classes_in_force_itself()
    {
        var sources = Sources();
        var binding = sources.Where(s => Bound().IsMatch(s.Text)).ToList();
        Assert.True(binding.Count >= 6, "The places that bind a customer are not found any more: " + string.Join(", ", binding.Select(b => b.Name)));
        foreach (var (name, text) in binding.Where(b => !WithoutClasses.ContainsKey(b.Name)))
        {
            var bound = Bound().Match(text);
            var assigned = Assigned().Match(text, bound.Index);
            Assert.True(assigned.Success && assigned.Index - bound.Index < 900 && assigned.Groups["value"].Value.Contains("FieldClassesOfCustomerAsync(", StringComparison.Ordinal),
                name + " binds a customer: set FieldClassOverlay.Current = await ...FieldClassesOfCustomerAsync(...) right after it, in the same method, or say here why its work needs no field classes.");
        }

        Assert.Empty(WithoutClasses.Keys.Except(binding.Select(b => b.Name), StringComparer.Ordinal));
        var elsewhere = sources.Where(s => Assigned().IsMatch(s.Text)).Select(s => s.Name).Except(binding.Select(b => b.Name), StringComparer.Ordinal).ToList();
        Assert.True(elsewhere.Count == 0, "Only the method that binds the customer sets the classes; set anywhere else they are gone when that method returns: " + string.Join(", ", elsewhere));
    }
}
