using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// The frozen calls of the released apps against today's server (slice S1.76a Build item 3; FR-HRM-ROA-02, API-01, API-12): <c>tests/Contracts/mobile/&lt;release&gt;/&lt;scenario&gt;.json</c> holds every
/// request a contract scenario sent when the release was frozen and the form of its answer; <c>mobile/tests/replay/run.ts</c> makes the same requests again, with no client code of today, while the
/// scenario's own test class prepares the records. How to freeze a release and what to do when a replay fails: <c>tests/Contracts/mobile/README.md</c>.
/// </summary>
internal static class ContractReplay
{
    public static string Folder => Path.Combine(ContractNode.RepositoryRoot(), "tests", "Contracts", "mobile");

    /// <summary>The frozen releases, oldest first.</summary>
    public static IReadOnlyList<string> Releases => [.. Directory.GetDirectories(Folder).Select(d => Path.GetFileName(d)!).OrderBy(Version.Parse)];

    /// <summary>Replays the scenario of every frozen release that has it; the newest must.</summary>
    public static async Task RunAsync(string scenario, WebApplication host, IReadOnlyDictionary<string, string> environment, Func<JsonObject, Task<JsonObject>> answer, CancellationToken ct)
    {
        foreach (var release in Releases)
        {
            var file = Path.Combine(Folder, release, scenario + ".json");
            if (!File.Exists(file))
            {
                Assert.True(release != Releases[^1], $"{scenario} has no frozen calls in tests/Contracts/mobile/{release}: run `pnpm contract:record {scenario}` in mobile/ (tests/Contracts/mobile/README.md)");
                continue;
            }

            await ContractNode.RunAsync(ContractNode.RepositoryRoot(), [Path.Combine("mobile", "tests", "replay", "run.ts"), file], string.Empty, new Uri(host.Urls.Single()).Port, environment, answer, null, ct);
        }
    }
}

/// <summary>
/// One phone-facing host per test class instead of one per test: starting a host and its first requests take about ten seconds, more than most scenarios (S1.76a, so the replay fits in the shard).
/// A scenario makes its own company and people, so it shares nothing with the next but the process. The hosts end with the test process, as the harness's own do.
/// </summary>
internal static class ContractHosts
{
    private static readonly ConcurrentDictionary<(TenancyFixture, string), Lazy<Task<WebApplication>>> Hosts = new();

    public static Task<WebApplication> SharedAsync(TenancyFixture fx, string of, Func<Task<WebApplication>> start) =>
        Hosts.GetOrAdd((fx, of), _ => new Lazy<Task<WebApplication>>(start)).Value;
}
