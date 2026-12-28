using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// S1.93 (CR-219, R-2840; GHR-06, FR-KRN-IAM-13): a value shows only from "read only" upwards. A reader that asks "not hidden" shows a masked amount in full, so the level "hidden" is named only where a masked
/// value has an answer of its own; everybody else asks <c>FieldAccessLevels.Shows</c>.
/// </summary>
public sealed partial class FieldLevelTests
{
    /// <summary>Who names the level, and what they do with a masked value.</summary>
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["FieldSecurity.cs"] = "the levels themselves",
        ["AccessEngine.cs"] = "works the levels out",
        ["AccessSnapshot.cs"] = "works the levels out",
        ["AccessExplainer.cs"] = "names each level",
        ["AccessAdministrationService.cs"] = "compares roles, level by level",
        ["PortableExportJob.cs"] = "leaves out whatever is not read in full",
        ["MobileSync.cs"] = "drops hidden and masked columns",
        ["AuditQueryService.cs"] = "shows a masked value as masked",
        ["DeviceService.cs"] = "masks",
        ["OrganizationAdministrationService.cs"] = "masks account numbers",
        ["CustomObjects.cs"] = "masks",
        ["CustomFieldAdministration.cs"] = "masks",
        ["HrReportExportReader.cs"] = "names each level",
        ["HrReportService.cs"] = "masks names",
        ["HrReportService.Assignment.cs"] = "masks",
        ["PersonNames.cs"] = "masks names",
        ["EmploymentService.Reads.cs"] = "masks",
        ["StatutoryRegistrationService.cs"] = "the number is always masked",
        ["EmployeeBankAccountService.cs"] = "the number is always masked",
        ["PayrollReportService.cs"] = "the number is always masked",
        ["PaymentBatchService.cs"] = "the number is always masked",
        ["PayGroupService.cs"] = "masks",
        ["PolicyService.cs"] = "masks",
    };

    [GeneratedRegex(@"FieldAccessLevel\.Hidden|[><]=?\s*FieldAccessLevel\.Masked|(?:==|!=|is|is not)\s*\(?FieldAccessLevel\.Masked", RegexOptions.CultureInvariant)]
    private static partial Regex NamesHidden();

    [Fact]
    public void GHR_06_S193_a_masked_value_is_not_shown_so_only_reviewed_readers_ask_for_the_level_hidden()
    {
        var found = Directory.EnumerateFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal) && !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"))
            .Where(f => NamesHidden().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetFileName(f)!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var unknown = found.Except(Reviewed.Keys, StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "Ask FieldAccessLevels.Shows, or say here what these do with a masked value: " + string.Join(", ", unknown));
        Assert.Equal(Reviewed.Keys.Order(StringComparer.Ordinal), found); // a name that is not used any more goes
    }
}
