using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// S1.84b (R-2288; FR-KRN-IAM-12, FR-XM-32): the kernel asks whether the approver holds the approval right in any company, so the handler of a held change must ask it again for the record:
/// reading it is not enough, because the reading may come from another role.
/// </summary>
public sealed partial class ActingRightTests
{
    /// <summary>Handlers whose change belongs to no company, or whose rule is written elsewhere, with where.</summary>
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["ApiClientRuntime.cs"] = "an API client belongs to the whole customer",
        ["PackManager.cs"] = "a pack belongs to the whole customer",
        ["FieldClassifications.cs"] = "a field class belongs to the whole customer",
        ["TextOverrideService.cs"] = "a text belongs to the whole customer",
        ["FieldKeyRotation.cs"] = "the key belongs to the whole customer",
        ["PersonMerger.cs"] = "PersonMerger.VisibleAsync asks the merge right for both persons",
    };

    [Fact]
    public void FR_KRN_IAM_12_FR_XM_32_R2288_every_held_change_asks_its_approval_right_for_the_record()
    {
        var found = 0;
        var wrong = new List<string>();
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin")))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Visible().Matches(text))
            {
                found++;
                if (!Asked().IsMatch(m.Value) && !Reviewed.ContainsKey(Path.GetFileName(file)))
                {
                    wrong.Add(Path.GetFileName(file));
                }
            }
        }

        Assert.True(found >= 25, $"{found} handlers found");
        Assert.True(wrong.Count == 0, "Ask the approval right for the record (IDataScopeFilter.AllowsActionAsync, or CoversCompanyAsync), or give a reason here: " + string.Join(", ", wrong));
    }

    /// <summary>The body of a handler's <c>VisibleAsync</c>, block or expression.</summary>
    [GeneratedRegex(@"public (?:async )?Task<bool> VisibleAsync\(HeldChange change.*?(?:\n    \}|;)\r?\n(?=\r?\n|\})", RegexOptions.Singleline)]
    private static partial Regex Visible();

    [GeneratedRegex(@"ActionAsync\(|CoversCompanyAsync\(|Scope, ""(?:approve|manage|assign|primary_approve)""|TrailScopes\.Assignments, ""assign""")]
    private static partial Regex Asked();
}
