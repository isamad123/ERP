using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Rules of recruitment that are checked on the source (slice S1.66a, Build items 2 and 3, "Rules and checks this slice must show"): the posting description leaves the
/// public careers service only through the sanitiser, and recruitment never writes persons, employments or compensation itself (the hire goes through the existing
/// services, part c).
/// </summary>
[Trait("Requirement", "FR-HRM-REC-02")]
[Trait("Requirement", "FR-HRM-REC-03")]
public sealed partial class RecruitmentTests
{
    private static readonly string Folder = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure", "Recruitment");

    [Fact]
    public void FR_HRM_REC_02_every_public_output_of_a_posting_description_goes_through_the_html_sanitiser()
    {
        var files = Directory.GetFiles(Folder, "Careers*.cs");
        Assert.NotEmpty(files);
        var problems = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (!DescriptionRead().IsMatch(line) || line.TrimStart().StartsWith("///", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!line.Contains("RichText.Sanitize(", StringComparison.Ordinal) && !line.Contains("Summary(", StringComparison.Ordinal) && !line.Contains("RichText.PlainText(", StringComparison.Ordinal))
                {
                    problems.Add($"{Path.GetFileName(file)}:{i + 1}: {line.Trim()}");
                }
            }
        }

        Assert.True(problems.Count == 0, "A posting description leaves the careers service without RichText.Sanitize: " + string.Join("; ", problems));

        // Summary itself is made from the sanitised text.
        var service = File.ReadAllText(Path.Combine(Folder, "CareersService.cs"));
        Assert.Matches(@"private static string Summary\(string description\)\s*\{\s*var text = RichText\.PlainText\(description\);", service);
    }

    [Fact]
    public void FR_HRM_REC_11_recruitment_code_never_writes_persons_employments_or_compensation_itself()
    {
        var problems = new List<string>();
        foreach (var file in Directory.GetFiles(Folder, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in ForbiddenWrite().Matches(text))
            {
                problems.Add($"{Path.GetFileName(file)}: {m.Value}");
            }
        }

        Assert.True(problems.Count == 0, "Recruitment writes a person, employment or compensation directly (use the hire and compensation services): " + string.Join("; ", problems));
    }

    [GeneratedRegex(@"\b\w+\.Description\b")]
    private static partial Regex DescriptionRead();

    [GeneratedRegex(@"new\s+(Person|Employment|EmploymentAssignment|EmploymentEvent|CompensationAssignment)\s*[\{(]|Set<(Person|Employment|EmploymentAssignment|EmploymentEvent|CompensationAssignment)>\(\)\s*\.\s*(Add|Update|Remove)|(insert\s+into|update|delete\s+from)\s+hrm\.(persons|employments|employment_assignments|employment_events|compensation_assignments)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenWrite();
}
