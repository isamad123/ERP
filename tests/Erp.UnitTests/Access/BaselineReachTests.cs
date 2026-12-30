using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.UnitTests.Access;

/// <summary>
/// Two ways a shipped role holds a right and still sees nothing (R-3463; FR-HRM-ROL-01, FR-KRN-IAM-12): its data scope is about a person ("own", "direct team") while the rows of the table belong
/// to a company, so the page says that none exist; or a service judges a value by a right no shipped role holds, so the value is hidden from everybody. The tests of the functions themselves used
/// wider rights and never showed it.
/// </summary>
public sealed partial class BaselineReachTests
{
    /// <summary>Rights whose reach fits no row, looked at one by one: "role right" with the reason.</summary>
    private static readonly Dictionary<string, string> NothingOnPurpose = new(StringComparer.Ordinal)
    {
        ["employee hrm.announcements.read"] = "the news page finds them by the audience they were sent to",
        ["employee hrm.assets.read_own"] = "found by who holds the asset, not by the asset's company",
        ["employee hrm.benefit_claims.read"] = "open: one's own amounts are closed (line A31 of the gap list, part G29)",
        ["employee hrm.expense_claim_lines.read"] = "a claim's page brings its lines; the claim is the person's",
        ["employee hrm.loan_installments.read"] = "open: one's own amounts are closed (line A31 of the gap list, part G29)",
        ["employee hrm.loan_transactions.read"] = "open: one's own amounts are closed (line A31 of the gap list, part G29)",
        ["employee hrm.provident_fund_ledger.read"] = "the statement and the total rewards ask for the account, which is the person's",
        ["employee hrm.travel_request_legs.read"] = "the traveller sees the journey as a party of the request",
        ["line_manager hrm.checklist_items.read"] = "tasks of a checklist are found by the link to the manager",
        ["line_manager hrm.field_journeys.read"] = "a journey is asked for a person, who is judged by the direct team",
        ["line_manager hrm.job_postings.read"] = "the hiring manager reads the postings of their own requisitions (PostingService)",
        ["line_manager hrm.posting_questions.read"] = "part of the posting's page",
        ["line_manager hrm.tasks.read"] = "a task is judged by the people it was given to",
        ["line_manager wf.workflow_instances.read"] = "one's own requests are found by who asked",
        ["line_manager wf.workflow_tasks.read"] = "the inbox finds the tasks by the person",
    };

    /// <summary>Values judged by a right no shipped role holds, looked at one by one: the right with the reason.</summary>
    private static readonly Dictionary<string, string> JudgedOnPurpose = new(StringComparer.Ordinal)
    {
    };

    private static readonly string[] Sources = ["src/Modules/Hrm/Erp.Hrm.Infrastructure", "src/Platform/Erp.Kernel.Infrastructure"];

    private static readonly Lazy<List<AccessManifest>> Manifests = new(() =>
        [.. Sources.Select(f => AccessManifest.Load(Path.Combine(Root(), f, "Access")))]);

    /// <summary>Every table that says how data scopes find its rows, by resource, with the dimensions they find them by (a child: those of its parent).</summary>
    private static readonly Lazy<Dictionary<string, HashSet<ScopeDimension>?>> Tables = new(() =>
        new[] { typeof(Erp.Hrm.Application.Generated.PayInputAccess).Assembly, typeof(Erp.Kernel.Application.Generated.Wf.WorkflowInstanceAccess).Assembly }
            .SelectMany(a => a.GetTypes()).Where(t => t.IsAbstract && t.IsSealed && t.Name.EndsWith("Access", StringComparison.Ordinal))
            .Select(t => t.GetProperty("Scope", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)).OfType<object>()
            .GroupBy(s => (string)Get(s, "Resource")!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Dimensions(g.First()), StringComparer.Ordinal));

    private static object? Get(object of, string property) => of.GetType().GetProperty(property)!.GetValue(of);

    /// <summary>Null for a table without a scope of its own: there the right alone decides.</summary>
    private static HashSet<ScopeDimension>? Dimensions(object target) =>
        Get(target, "Via") is { } via ? Dimensions(Get(via, "Parent")!)
        : (bool)Get(target, "IsScoped")! ? [.. ((IDictionary)Get(target, "Locators")!).Keys.Cast<ScopeDimension>()]
        : null;

    private static bool Fits(string scope, HashSet<ScopeDimension>? by) => by is null || scope switch
    {
        "own" => by.Overlaps([ScopeDimension.Employment, ScopeDimension.Person, ScopeDimension.User]),
        "direct_team" => by.Overlaps([ScopeDimension.Employment, ScopeDimension.Person]),
        "subtree" => by.Overlaps([ScopeDimension.Employment, ScopeDimension.Person, ScopeDimension.OrgUnit]),
        _ => true,
    };

    private static Dictionary<string, (HashSet<string> Held, Dictionary<string, string> Scopes)> Roles()
    {
        var codes = AccessSetup.HandWritten.Concat(Manifests.Value.SelectMany(m => m.Permissions)).Select(p => p.Code).Distinct(StringComparer.Ordinal).ToList();
        return Manifests.Value.SelectMany(m => m.Roles).GroupBy(r => r.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
        {
            var except = g.SelectMany(r => r.Except ?? []).SelectMany(p => AccessSetup.Matching(p, codes)).ToHashSet(StringComparer.Ordinal);
            var scopes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (resource, scope) in g.SelectMany(r => r.Scopes ?? new Dictionary<string, string>()))
            {
                scopes[resource] = scope;
            }

            return (g.SelectMany(r => r.Permissions).SelectMany(p => AccessSetup.Matching(p, codes)).Where(p => !except.Contains(p)).ToHashSet(StringComparer.Ordinal), scopes);
        }, StringComparer.Ordinal);
    }

    private static string ResourceOf(string permission) => permission[..permission.LastIndexOf('.')];

    [Fact]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    [Trait("Requirement", "FR-HRM-LON-02")]
    [Trait("Requirement", "FR-HRM-EXP-02")]
    public void FR_HRM_ROL_01_R3463_every_reading_right_of_a_shipped_role_reaches_some_row()
    {
        Assert.True(Tables.Value.Count > 200, $"only {Tables.Value.Count} tables were found");
        var found = Roles().SelectMany(role => role.Value.Held
                .Where(p => p[(p.LastIndexOf('.') + 1)..].StartsWith("read", StringComparison.Ordinal) && Tables.Value.ContainsKey(ResourceOf(p)))
                .Select(p => (Role: role.Key, Right: p, Scope: role.Value.Scopes.GetValueOrDefault(ResourceOf(p)) ?? role.Value.Scopes.GetValueOrDefault("*") ?? "none"))
                .Where(x => x.Scope == "none" ? Tables.Value[ResourceOf(x.Right)] is not null : !Fits(x.Scope, Tables.Value[ResourceOf(x.Right)])))
            .ToDictionary(x => $"{x.Role} {x.Right}", x => x.Scope, StringComparer.Ordinal);
        var open = found.Where(f => !NothingOnPurpose.ContainsKey(f.Key)).Select(f => $"{f.Key} (reach {f.Value})").Order(StringComparer.Ordinal).ToList();
        Assert.True(open.Count == 0, "a reach that fits no row of the table; give the resource a scope of its own in baseline-roles.json, for example \"all\":\n" + string.Join('\n', open));
        Assert.All(NothingOnPurpose.Keys, k => Assert.True(found.ContainsKey(k), $"{k} reaches rows now: take it off the list"));
    }

    [GeneratedRegex("""\b(?:[fF]ields|fieldAccess|access)\w*\.(?<how>PlanAsync|ForAsync|ForEveryRowAsync|LevelAsync)\(\s*(?:[\w.]+\.)?(?<name>\w+Access)\.Fields\s*,(?<rest>[^;]{0,200}?"[a-z_]+")""")]
    private static partial Regex Asked();

    [GeneratedRegex("\"(?<action>[a-z_]+)\"")]
    private static partial Regex Action();

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-04")]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    public void FR_HRM_REC_04_R3463_no_value_is_judged_by_a_right_that_no_shipped_role_holds()
    {
        var catalogs = new[] { typeof(Erp.Hrm.Application.Generated.PayInputAccess).Assembly, typeof(Erp.Kernel.Application.Generated.Wf.WorkflowInstanceAccess).Assembly }.SelectMany(a => a.GetTypes())
            .Where(t => t.IsAbstract && t.IsSealed && t.Name.EndsWith("Access", StringComparison.Ordinal) && t.GetProperty("Fields", BindingFlags.Public | BindingFlags.Static) is not null)
            .GroupBy(t => t.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => ((FieldCatalog)g.First().GetProperty("Fields")!.GetValue(null)!).Resource, StringComparer.Ordinal);
        var held = Roles().Values.SelectMany(r => r.Held).ToHashSet(StringComparer.Ordinal);
        var asked = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Sources
            .SelectMany(f => Directory.EnumerateFiles(Path.Combine(Root(), f), "*.cs", SearchOption.AllDirectories)).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            foreach (Match m in Asked().Matches(File.ReadAllText(file)))
            {
                if (catalogs.TryGetValue(m.Groups["name"].Value, out var resource))
                {
                    asked.TryAdd($"{resource}.{(m.Groups["how"].Value != "LevelAsync" && Action().Match(m.Groups["rest"].Value) is { Success: true } a ? a.Groups["action"].Value : "read")}", Path.GetFileName(file));
                }
            }
        }

        Assert.True(asked.Count > 60, $"only {asked.Count} were found");
        var open = asked.Where(a => !held.Contains(a.Key) && !JudgedOnPurpose.ContainsKey(a.Key)).Select(a => $"{a.Key} ({a.Value})").ToList();
        Assert.True(open.Count == 0, "values judged by a right no shipped role holds are hidden from everybody:\n" + string.Join('\n', open));
        Assert.All(JudgedOnPurpose.Keys, k => Assert.True(asked.ContainsKey(k) && !held.Contains(k), $"{k} is no longer asked, or a role holds it now: take it off the list"));
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
