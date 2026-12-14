using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Sync;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.65a item 4 (FR-HRM-API-12, FR-HRM-ROA-02, FR-HRM-OFF-16): the contract between the app and the server. The app's REAL API client layer
/// (TypeScript, <c>mobile/packages/api-client</c>) runs under Node against this process's API host, which listens on a loopback port and serves the
/// customer's host name (a real PostgreSQL customer database, no mocks): sign-in with device registration, the policy answer, idempotent writes
/// with receipts, delta sync, a resumable chunked upload, push-token registration, a server-ordered wipe, the minimum version. (The phone rate limits are tested on the server in SyncTests; the client's handling of a 429 answer is a unit test of the client layer.)
/// Each scenario runs twice: with the current client and with the <b>previous released client</b> (a pinned copy under <c>tests/Mobile/previous</c>,
/// updated at every release), so a server change that breaks an installed app fails here before it ships (ROA-02). Losing and regaining the network
/// is simulated by cutting the client's transport, and a changed phone clock by moving the client's clock; the Node side asks this test for what a
/// phone cannot do (an administrator revoking it) over a line protocol on stdout and stdin.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MobileContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim ProvisionGate = new(1, 1);
    private static string? provisionedFor;

    private readonly string _files = Directory.CreateTempSubdirectory("erp-mobile-contract-").FullName;
    private readonly Documents.TestRecordBook _book = new();
    private readonly Dictionary<string, Func<Task>> _restore = [];
    private IdentityHarness h = null!;
    private WebApplication _real = null!;

    private string C => "mct" + fx.Suffix;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ProvisionGate.WaitAsync(Ct);
        try
        {
            if (provisionedFor != fx.Suffix)
            {
                await fx.ProvisionAsync(C, Ct);
                await fx.SetClaimAsync(C, "addons", new JsonArray("mobile.apps"), Ct);
                provisionedFor = fx.Suffix;
            }
        }
        finally
        {
            ProvisionGate.Release();
        }

        // An in-process host for what the test itself does (users, administrator calls), and the host the phone talks to: the same customer database
        // on a real loopback port. The phone host runs on the real clock (the phone's own requests carry real times).
        var clock = new TestClock();
        h = new IdentityHarness(fx, await fx.StartAppAsync(SyncTestSupport.Map, Ct, services => Services(services, clock, realClock: false)), clock);
        _real = await fx.StartAppAsync(SyncTestSupport.Map, Ct, services => Services(services, clock, realClock: true), realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0)));
    }

    private void Services(IServiceCollection services, TestClock clock, bool realClock)
    {
        if (!realClock)
        {
            services.RemoveAll<Erp.BuildingBlocks.Domain.Time.IClock>();
            services.AddSingleton<Erp.BuildingBlocks.Domain.Time.IClock>(clock);
        }

        Documents.DocumentTestServices.Register(services, _files);
        services.AddSingleton(_book);
        services.AddScoped<Erp.Kernel.Contracts.Documents.IAttachmentOwner, Documents.TestRecordOwner>();
        SyncTestSupport.Register(services);
        RecordingPushProvider.Register(services);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var undo in _restore.Values)
        {
            await undo();
        }

        await _real.DisposeAsync();
        await h.App.DisposeAsync();
        Directory.Delete(_files, recursive: true);
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var scenario in new[]
        {
            "sign_in_policy_and_refresh", "idempotent_command_survives_a_lost_connection", "clock_change_is_reported_with_the_action",
            "delta_sync_resumes_after_a_restart_and_after_a_bad_token", "interrupted_upload_resumes_and_completes",
            "push_registration_without_a_provider_is_a_stable_refusal", "revoked_phone_is_told_to_wipe_and_can_confirm", "minimum_version_is_reported",
        })
        {
            data.Add(scenario, "current");
            data.Add(scenario, "previous");
        }

        // S1.65b (items 6 to 11): the flows part b added to the client layer; the previous client has none of them until a release pins this one.
        foreach (var scenario in new[]
        {
            "endpoint_lookup_gives_the_customer_host", "step_up_then_sign_out_ends_the_session", "device_approval_is_reported_until_trusted",
            "revoked_phone_wipes_everything_then_confirms", "outbox_and_offline_store_sync_against_a_real_host",
        })
        {
            data.Add(scenario, "current");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-ROA-02")]
    [Trait("Requirement", "FR-HRM-OFF-16")]
    [Trait("Requirement", "FR-HRM-MOB-25")]
    [Trait("Requirement", "FR-HRM-MOB-28")]
    public async Task FR_HRM_API_12_the_app_client_layer_keeps_its_contract_with_the_server(string scenario, string client)
    {
        var (user, login, _) = await h.ActiveUserAsync(C, Ct);
        var company = (Guid)await ScalarAsync("select id from org.companies order by created_at limit 1");
        var record = _book.Add(company, [user], [user]);
        var restoreChunk = await h.SetSettingAsync(C, "itg.upload.chunk_bytes", "65536", null, Ct);
        var restoreOffline = await h.SetSettingAsync(C, "itg.mobile.max_offline_hours", "48", null, Ct); // offline is off until the customer sets it (runbook section 3)
        try
        {
            var root = RepositoryRoot();
            var clientRoot = client == "current"
                ? Path.Combine(root, "mobile", "packages", "api-client", "src")
                : Path.Combine(root, "tests", "Mobile", "previous", "api-client", "src");
            await RunAsync(root, scenario, clientRoot, login, record, user);
        }
        finally
        {
            await restoreOffline();
            await restoreChunk();
        }
    }

    private async Task RunAsync(string root, string scenario, string clientRoot, string login, Guid record, Guid user)
    {
        var port = new Uri(_real.Urls.Single()).Port;
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "--experimental-transform-types", "--no-warnings", Path.Combine("mobile", "tests", "contract", "run.ts"), scenario })
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["CLIENT_ROOT"] = clientRoot;
        start.Environment["CONTRACT_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["CONTRACT_HOST"] = TenancyFixture.HostOf(C);
        start.Environment["CONTRACT_CODE"] = C;
        start.Environment["CONTRACT_CONSOLE"] = TenancyFixture.ConsoleHost; // the control-plane host of the company-code lookup (S1.65b)
        start.Environment["CONTRACT_LOGIN"] = login;
        start.Environment["CONTRACT_PASSWORD"] = IdentityHarness.Password;
        start.Environment["CONTRACT_RECORD"] = record.ToString();

        using var node = Process.Start(start) ?? throw new InvalidOperationException("Node.js 22 or later is required for the mobile contract tests (it must be on the PATH).");
        var stderr = node.StandardError.ReadToEndAsync(Ct);
        string? verdict = null;
        var output = new StringBuilder();
        while (await node.StandardOutput.ReadLineAsync(Ct) is { } line)
        {
            output.AppendLine(line);
            if (line.StartsWith("@@ASK ", StringComparison.Ordinal))
            {
                var answer = await AnswerAsync(JsonNode.Parse(line[6..])!.AsObject(), user);
                await node.StandardInput.WriteLineAsync(answer.ToJsonString().AsMemory(), Ct);
                await node.StandardInput.FlushAsync(Ct);
            }
            else if (line.StartsWith("@@OK", StringComparison.Ordinal) || line.StartsWith("@@FAIL", StringComparison.Ordinal))
            {
                verdict = line;
            }
        }

        await node.WaitForExitAsync(Ct);
        Assert.True(verdict == "@@OK" && node.ExitCode == 0, $"scenario {scenario} ({Path.GetFileName(Path.GetDirectoryName(clientRoot))}): {verdict}\n{output}\n{await stderr}");
    }

    private async Task<JsonObject> AnswerAsync(JsonObject ask, Guid user)
    {
        switch ((string?)ask["kind"])
        {
            case "revoke_device":
                var device = (Guid)await ScalarAsync("select id from iam.devices where user_id = $1 order by created_at desc limit 1", user);
                var revoked = await h.PostAsync(C, $"/api/iam/devices/{device}/revoke", new { reason = "lost" }, h.AdminToken(C), Ct);
                Assert.Equal(HttpStatusCode.NoContent, revoked.Status);
                return new JsonObject { ["ok"] = true };
            case "new_device_approval":
                await Setting("new_device", "iam.device.new_device", (bool?)ask["on"] == true ? JsonSerializer.Serialize("approval") : null);
                return new JsonObject { ["ok"] = true };
            case "trust_device":
                var pending = (Guid)await ScalarAsync("select id from iam.devices where user_id = $1 and trust_state = 'pending' order by created_at desc limit 1", user);
                var trusted = await h.PostAsync(C, $"/api/iam/devices/{pending}/trust", new { reason = "contract" }, h.AdminToken(C), Ct);
                Assert.True(trusted.Status is HttpStatusCode.NoContent or HttpStatusCode.OK, trusted.Body);
                return new JsonObject { ["ok"] = true };
            case "set_min_version":
                await Setting("min", "itg.mobile.min_version.android", (string?)ask["version"] is { Length: > 0 } v ? JsonSerializer.Serialize(v) : null);
                return new JsonObject { ["ok"] = true };
            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }

    private async Task Setting(string slot, string key, string? json)
    {
        if (_restore.Remove(slot, out var undo))
        {
            await undo();
        }

        if (json is not null)
        {
            _restore[slot] = await h.SetSettingAsync(C, key, json, null, Ct);
        }
    }

    private async Task<object> ScalarAsync(string sql, params object[] values)
    {
        await using var c = await h.OwnerAsync(C, Ct);
        await using var command = new Npgsql.NpgsqlCommand(sql, c);
        foreach (var v in values)
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = v });
        }

        return (await command.ExecuteScalarAsync(Ct))!;
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
