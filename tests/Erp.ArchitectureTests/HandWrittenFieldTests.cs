using System.Reflection;
using Erp.BuildingBlocks.Application.Security;
using Erp.ArchitectureTests.Rules;
using Erp.Hrm.Infrastructure.Access;

namespace Erp.ArchitectureTests;

/// <summary>
/// S1.84b (R-2291; R-2140; FR-KRN-IAM-13, FR-ADM-ROL-03): "nobody gives a role that shows more than they see" compares fields, so every field a service makes by hand and asks
/// field rules about must be in the list the comparison reads.
/// </summary>
public sealed class HandWrittenFieldTests
{
    private static readonly BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    [Fact]
    public void FR_KRN_IAM_13_R2291_every_hand_written_field_list_is_compared_when_a_role_is_given()
    {
        var known = HrmFieldResources.HandWritten.Concat(HrmFieldResources.All.Select(r => r.Fields)).ToHashSet(ReferenceEqualityComparer.Instance);
        var missing = new[] { typeof(HrmFieldResources).Assembly, typeof(Kernel.Infrastructure.Access.AccessEngine).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.ContainsGenericParameters && t.Namespace?.Contains(".Generated", StringComparison.Ordinal) != true)
            .SelectMany(t => t.GetFields(Static).Where(f => f.FieldType == typeof(FieldCatalog) && !f.IsLiteral).Select(f => (Name: $"{t.FullName}.{f.Name}", Value: f.GetValue(null))))
            .Where(x => !known.Contains(x.Value!))
            .Select(x => x.Name)
            .ToList();
        Assert.True(missing.Count == 0, "Add to HrmFieldResources.HandWritten: " + string.Join(", ", missing));
        Assert.True(HrmFieldResources.HandWritten.Count >= 23, "the list lost an entry");
    }

    /// <summary>A list made inside a method cannot be found by its type; the places that do it are named here with why.</summary>
    [Fact]
    public void FR_KRN_IAM_13_R2291_fields_are_made_by_hand_only_in_reviewed_places()
    {
        string[] reviewed =
        [
            "AccessAdministrationService.cs", // the custom fields of the comparison itself
            "HrmFieldResources.cs", "RecordFileRules.cs", "VaultAccess.cs", "LocationMapService.cs", "TaskService.Insight.cs", "TrailViews.cs", // static lists, checked above
            "PortableExportJob.cs", // the two paper fields of VaultAccess, by the same resource and keys
        ];
        var found = Directory.EnumerateFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal) && !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"))
            .Where(f => File.ReadAllText(f).Contains("new FieldInfo(", StringComparison.Ordinal))
            .Select(Path.GetFileName);
        Assert.Equal(reviewed.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }
}
