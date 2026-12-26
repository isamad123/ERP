using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Runs one contract scenario of <c>mobile/tests/contract</c> under Node 22 against a loopback API host (slice S1.65a item 4; shared by the attendance scenarios of S1.68a):
/// the scenario's <c>@@ASK</c> lines are answered by the test (what a phone cannot do), and its <c>@@OK</c> or <c>@@FAIL</c> line is the verdict.
/// </summary>
internal static class ContractNode
{
    /// <summary>S1.76d: <c>CONTRACT_CLIENT_ROOT</c> names the client layer of an app that is already installed (its <c>api-client/src</c>, kept in a folder <c>mobile/packages/api-client</c>);
    /// the scenarios of the current client then run with it, so every function of that app is tried on today's server (<c>pnpm assurance --client</c>). The pinned previous client stays itself.</summary>
    public static Task RunAsync(string root, string scenario, string clientRoot, int port, IReadOnlyDictionary<string, string> environment, Func<JsonObject, Task<JsonObject>> answer,
        CancellationToken ct) => RunAsync(root, [Path.Combine("mobile", "tests", "contract", "run.ts"), scenario],
            Environment.GetEnvironmentVariable("CONTRACT_CLIENT_ROOT") is { Length: > 0 } installed && clientRoot == Path.Combine(root, "mobile", "packages", "api-client", "src") ? installed : clientRoot,
            port, environment, answer, null, ct);

    /// <summary>The same for another runner (S1.76a): its script with arguments, and a listener for the lines it prints before the verdict.</summary>
    public static async Task RunAsync(string root, string[] script, string clientRoot, int port, IReadOnlyDictionary<string, string> environment, Func<JsonObject, Task<JsonObject>> answer,
        Action<string>? listener, CancellationToken ct)
    {
        var scenario = script[^1];
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in script.Prepend("--no-warnings").Prepend("--experimental-transform-types"))
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["CLIENT_ROOT"] = clientRoot;
        start.Environment["CONTRACT_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        using var node = Process.Start(start) ?? throw new InvalidOperationException("Node.js 22 or later is required for the mobile contract tests (it must be on the PATH).");
        var stderr = node.StandardError.ReadToEndAsync(ct);
        string? verdict = null;
        var output = new StringBuilder();
        while (await node.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            output.AppendLine(line);
            listener?.Invoke(line);
            if (line.StartsWith("@@ASK ", StringComparison.Ordinal))
            {
                var reply = await answer(JsonNode.Parse(line[6..])!.AsObject());
                await node.StandardInput.WriteLineAsync(reply.ToJsonString().AsMemory(), ct);
                await node.StandardInput.FlushAsync(ct);
            }
            else if (line.StartsWith("@@OK", StringComparison.Ordinal) || line.StartsWith("@@FAIL", StringComparison.Ordinal))
            {
                verdict = line;
            }
        }

        await node.WaitForExitAsync(ct);
        Assert.True(verdict == "@@OK" && node.ExitCode == 0, $"scenario {scenario} ({Path.GetFileName(Path.GetDirectoryName(clientRoot))}): {verdict}\n{output}\n{await stderr}");
    }

    public static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
