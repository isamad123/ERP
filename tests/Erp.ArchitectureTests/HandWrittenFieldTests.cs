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
    public void FR_KRN_IAM_13_S184a_every_hand_written_field_joins_the_catalogue_field_rules_are_judged_by()
    {
        var known = HrmFieldResources.HandWritten.Concat(HrmFieldResources.All.Select(r => r.Fields)).SelectMany(c => c.DesignFields.Select(f => (c.Resource, f.Key))).ToHashSet();
        var missing = new[] { typeof(HrmFieldResources).Assembly, typeof(Kernel.Infrastructure.Access.AccessEngine).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.ContainsGenericParameters && t.Namespace?.Contains(".Generated", StringComparison.Ordinal) != true)
            .SelectMany(t => t.GetFields(Static).Where(f => f.FieldType == typeof(FieldCatalog) && !f.IsLiteral).Select(f => (Name: $"{t.FullName}.{f.Name}", Value: f.GetValue(null))))
            .Where(x => x.Value is FieldCatalog c && !c.DesignFields.All(f => known.Contains((c.Resource, f.Key)) || Generated(c.Resource, f)))
            .Select(x => x.Name)
            .ToList();
        Assert.True(missing.Count == 0, "Add to HrmFieldResources.HandWritten: " + string.Join(", ", missing));
        Assert.True(HrmFieldResources.HandWritten.Count + HrmFieldResources.All.Count >= 13, "the list lost an entry");
    }

    /// <summary>A record's own file column is in the generated catalogue with the same class.</summary>
    private static bool Generated(string resource, Erp.BuildingBlocks.Application.Security.FieldInfo field) => Hrm.Infrastructure.Generated.HrmResourceCatalog.All.Concat(Kernel.Infrastructure.Generated.KernelResourceCatalog.All)
        .Any(r => r.Resource == resource && r.Fields.DesignFields.Any(f => f.Key == field.Key && f.FieldClass == field.FieldClass));

    /// <summary>A list made inside a method cannot be found by its type; the places that do it are named here with why.</summary>
    [Fact]
    public void FR_KRN_IAM_13_S184a_fields_are_made_by_hand_only_in_reviewed_places()
    {
        string[] reviewed =
        [
            "AccessAdministrationService.cs", // the custom fields of the comparison itself (S1.84b)
            "HrmFieldResources.cs", "RecordFileRules.cs", "VaultAccess.cs", "LocationMapService.cs", "TaskService.Insight.cs", "TrailViews.cs", // static lists, checked above
            "PortableExportJob.cs", // the two paper fields of VaultAccess and the letters' hr_letters, by the same resources and keys
        ];
        var found = Directory.EnumerateFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal) && !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"))
            .Where(f => File.ReadAllText(f).Contains("new FieldInfo(", StringComparison.Ordinal))
            .Select(Path.GetFileName);
        Assert.Equal(reviewed.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }
}
