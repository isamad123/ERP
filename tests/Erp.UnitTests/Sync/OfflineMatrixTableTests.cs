using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Erp.UnitTests.Sync;

/// <summary>
/// Slice S1.76a Build item 1 (FR-HRM-OFF-16): the offline matrix (<c>mobile/tests/offline/matrix.json</c>, run by <c>Erp.IntegrationTests.OfflineMatrix</c>) knows every kind of action a phone may
/// queue. A module that declares a new mobile command, or an app that queues a new code, fails here until the command has a row of the matrix or a written reason why it is never queued.
/// </summary>
public sealed partial class OfflineMatrixTableTests
{
    private static readonly string Root = RepositoryRoot();

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-16")]
    public void FR_HRM_OFF_16_every_command_a_phone_may_queue_has_a_row_of_the_matrix()
    {
        var table = Table();
        var problems = Problems(Manifests(), Codes(table, "kinds"), table["notQueued"]!.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!));
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-16")]
    public void FR_HRM_OFF_16_every_code_the_app_queues_has_a_row_of_the_matrix()
    {
        var queued = Directory.EnumerateFiles(Path.Combine(Root, "mobile", "packages", "api-client", "src"), "*.ts")
            .Concat(Directory.EnumerateFiles(Path.Combine(Root, "mobile", "apps", "app", "src"), "*.ts*", SearchOption.AllDirectories))
            .Where(f => !f.Contains(".test.", StringComparison.Ordinal))
            .SelectMany(f => CommandConstants().Matches(File.ReadAllText(f)))
            .SelectMany(m => Code().Matches(m.Value)).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("hrm.task.start", queued); // the scan reads the app's own way of naming its commands
        Assert.Contains("hrm.helpdesk.ticket", queued);
        Assert.Empty(queued.Except(Codes(Table(), "kinds")));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-16")]
    public void FR_HRM_OFF_16_the_check_finds_a_missing_row_a_row_nobody_declares_and_an_empty_reason()
    {
        var problems = Problems(new Dictionary<string, bool> { ["a.queued"] = true, ["a.online"] = false, ["a.reasoned"] = false, ["a.wrong"] = true }, ["b.gone"],
            new Dictionary<string, string> { ["a.reasoned"] = "needs the server", ["a.wrong"] = "forgotten" });
        Assert.Equal(["a.online", "a.queued", "a.wrong", "b.gone"], problems.Select(p => p.Split(':')[0]).Order(StringComparer.Ordinal));
        Assert.Single(Problems(new Dictionary<string, bool> { ["a.online"] = false }, [], new Dictionary<string, string> { ["a.online"] = " " }));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-16")]
    public void FR_HRM_OFF_16_every_expectation_of_the_matrix_names_a_fault_of_it()
    {
        var table = Table();
        var faults = Codes(table, "faults").ToHashSet(StringComparer.Ordinal);
        foreach (var (kind, row) in table["kinds"]!.AsObject())
        {
            Assert.Empty(row!["expect"]!.AsObject().Select(e => e.Key).Where(f => !faults.Contains(f)).Select(f => $"{kind}: {f}"));
        }
    }

    /// <summary>What is wrong with the table, given each declared command and whether it may be captured offline.</summary>
    private static List<string> Problems(Dictionary<string, bool> declared, List<string> rows, Dictionary<string, string> notQueued)
    {
        List<string> problems = [];
        foreach (var (code, offline) in declared)
        {
            if (!rows.Contains(code) && (offline || string.IsNullOrWhiteSpace(notQueued.GetValueOrDefault(code))))
            {
                problems.Add($"{code}: declared in a mobile-commands.json without a row in mobile/tests/offline/matrix.json (add it to `kinds` with its builder in kinds.ts"
                    + (offline ? ")" : ", or say in `notQueued` why the app never queues it)"));
            }
        }

        problems.AddRange(rows.Concat(notQueued.Keys).Where(c => !declared.ContainsKey(c)).Select(c => $"{c}: in the matrix, but no module declares it any more"));
        return problems;
    }

    private static Dictionary<string, bool> Manifests() => Directory.EnumerateFiles(Path.Combine(Root, "src"), "mobile-commands.json", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        .SelectMany(f => JsonNode.Parse(File.ReadAllText(f))!["commands"]!.AsArray())
        .ToDictionary(c => (string)c!["code"]!, c => (bool)c!["offline"]!);

    private static JsonNode Table() => JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "mobile", "tests", "offline", "matrix.json")))!;

    private static List<string> Codes(JsonNode table, string part) => [.. table[part]!.AsObject().Select(p => p.Key)];

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found.");
    }

    /// <summary>A command code as the app writes it: a constant named for commands (one code or an object of them), or <c>command: '…'</c> in a request.</summary>
    [GeneratedRegex(@"const \w*COMMANDS?\s*=\s*(?:'[^']+'|\{[^}]*\})|command:\s*'[^']+'")]
    private static partial Regex CommandConstants();

    [GeneratedRegex(@"'([a-z][a-z0-9_]*(?:\.[a-z0-9_]+)+)'")]
    private static partial Regex Code();
}
