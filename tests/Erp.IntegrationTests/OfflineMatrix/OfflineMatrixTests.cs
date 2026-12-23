using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Mobile;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.OfflineMatrix;

/// <summary>
/// Slice S1.76a Build items 1 and 2 (FR-HRM-OFF-16; OFF-03 to -06, OFF-09, OFF-10, OFF-12 to -14, SYN-03, SYN-07; FR-XM-26): every kind of action the phone queues, crossed with every way a network, a phone
/// or a server can fail it. The app's REAL client layer (outbox, offline store on a file, uploader, coordinator) runs under Node; between it and this process's real API host and PostgreSQL stands a proxy
/// that loses, repeats, reorders and cuts. The table is <c>mobile/tests/offline/matrix.json</c>, one test per row (<c>pnpm assurance</c> in <c>mobile/</c> runs all of it;
/// <c>OFFLINE_FAULT=lost_reply</c> one column, <c>OFFLINE_CLIENT_ROOT</c> another release's client layer). A row's cells all run, also after one failed; <c>OFFLINE_MATRIX_REPORT=folder</c> writes the results as a table.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "MobileAssurance")]
public sealed class OfflineMatrixTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<TenancyFixture, Lazy<Task<OfflineMatrixRig>>> Rigs = new();

    private AccessHarness _h = null!;
    private OfflineMatrixRig _rig = null!;
    private static WebApplication? host;
    private static Task<WebApplication>? next;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Folder => Path.Combine(ContractNode.RepositoryRoot(), "mobile", "tests", "offline");

    public static TheoryData<string> Rows()
    {
        var data = new TheoryData<string>();
        foreach (var (kind, _) in Table()["kinds"]!.AsObject())
        {
            data.Add(kind);
        }

        return data;
    }

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "ofm");
        _rig = await Rigs.GetOrAdd(fx, f => new Lazy<Task<OfflineMatrixRig>>(() => OfflineMatrixRig.CreateAsync(f, _h))).Value;
        // One host serves every row until the row's restart puts the next one, started meanwhile, in its place. The last two end with the process, as the harness's own do.
        host ??= await StartHostAsync();
        next ??= Task.Run(StartHostAsync, CancellationToken.None);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [MemberData(nameof(Rows))]
    [Trait("Requirement", "FR-HRM-OFF-16")]
    [Trait("Requirement", "FR-HRM-OFF-05")]
    [Trait("Requirement", "FR-HRM-OFF-06")]
    [Trait("Requirement", "FR-HRM-OFF-09")]
    [Trait("Requirement", "FR-HRM-OFF-12")]
    [Trait("Requirement", "FR-HRM-OFF-13")]
    [Trait("Requirement", "FR-HRM-OFF-14")]
    public async Task FR_HRM_OFF_16_every_fault_leaves_one_outcome_the_person_can_see(string kind)
    {
        var root = ContractNode.RepositoryRoot();
        var cells = new List<JsonObject>();
        var environment = new Dictionary<string, string> { ["CONTRACT_HOST"] = TenancyFixture.HostOf(_h.Code) };
        var client = Environment.GetEnvironmentVariable("OFFLINE_CLIENT_ROOT") is { Length: > 0 } other ? other : Path.Combine(root, "mobile", "packages", "api-client", "src");
        var fault = Environment.GetEnvironmentVariable("OFFLINE_FAULT");
        try
        {
            await ContractNode.RunAsync(root, [Path.Combine(Folder, "run.ts"), kind, .. fault is { Length: > 0 } f ? new[] { f } : []], client, PortOf(host!),
                environment, AnswerAsync, line =>
                {
                    if (line.StartsWith("@@CELL ", StringComparison.Ordinal))
                    {
                        cells.Add(JsonNode.Parse(line[7..])!.AsObject());
                    }
                }, Ct);
        }
        finally
        {
            Report(kind, cells);
        }

        if (string.IsNullOrEmpty(fault))
        {
            var columns = Table()["faults"]!.AsObject().Where(c => c.Value!["only"] is not JsonArray only || only.Any(k => (string?)k == kind)).Select(c => c.Key);
            Assert.Equal(columns, cells.Select(c => (string)c["fault"]!)); // no cell was left out
        }
    }

    private async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        if ((string?)ask["kind"] != "restart_host")
        {
            return await _rig.AnswerAsync(ask);
        }

        await host!.DisposeAsync(); // the process that took the action is gone; the one that answers the phone now has never seen it
        host = await next!;
        next = null;
        return new JsonObject { ["port"] = PortOf(host) };
    }

    /// <summary>The phone's host: the same customer database on a real loopback port, on the harness's clock (tokens too, whose lives are otherwise the machine clock's).</summary>
    private async Task<WebApplication> StartHostAsync()
    {
        var app = await fx.StartAppAsync(null, CancellationToken.None, Services, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0)));
        await _rig.WarmAsync(PortOf(app));
        return app;
    }

    private void Services(IServiceCollection services)
    {
        services.RemoveAll<IClock>();
        services.AddSingleton<IClock>(_h.Clock);
        Documents.DocumentTestServices.Register(services, _h.FilesRoot);
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            o.TokenValidationParameters.LifetimeValidator = (_, expires, _, _) => expires > DateTime.UtcNow || expires > _h.Clock.UtcNow.UtcDateTime);
    }

    private static int PortOf(WebApplication host) => new Uri(host.Urls.Single()).Port;

    private static JsonNode Table() => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "matrix.json")))!;

    private static void Report(string kind, List<JsonObject> cells)
    {
        if (Environment.GetEnvironmentVariable("OFFLINE_MATRIX_REPORT") is not { Length: > 0 } folder)
        {
            return;
        }

        Directory.CreateDirectory(folder);
        var text = new StringBuilder();
        foreach (var cell in cells)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| `{kind}` | `{cell["fault"]}` | {cell["expected"]} | {((bool)cell["ok"]! ? "passed" : "FAILED " + cell["detail"])} | {cell["ms"]} |");
        }

        File.WriteAllText(Path.Combine(folder, kind + ".md"), text.ToString());
    }
}
