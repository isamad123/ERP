using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Infrastructure;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Erp.IntegrationTests.Fleet;

/// <summary>
/// Slice S1.63a through the console (FR-ADM-PLT-05, FR-KRN-TEN-11; R-670, R-671, R-675, R-677): a provisioning person plans and asks to start a release
/// over production, cannot approve it; a platform admin approves and the API host runs it in its background; the failed customer answers the maintenance
/// body and is listed on the dashboard; a support person reads but may not plan. Every log line the host writes is captured: none carries the customer
/// value the failing migration raised (log-capture test of "no customer value in logs or in cp error text").
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FleetConsoleTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Action<ILogger, Exception?> Probe = LoggerMessage.Define(LogLevel.Warning, new EventId(1, "probe"), "log capture works");

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
    }

    /// <summary>The shipped release plus one kernel file that fails in <paramref name="failing"/>'s database, quoting customer values.</summary>
    private string ReleaseRoot(string version, string failing)
    {
        var root = Directory.CreateDirectory(fx.TempFile("fleet-root-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string Real(string relative) => Path.Combine(MigratedDatabases.Root, relative);
        string Mine(string relative) => Path.Combine(root, relative);
        foreach (var folder in new[] { "src/Modules/Hrm/Erp.Hrm.Infrastructure/Migrations", "src/Platform/Erp.Kernel.Infrastructure/Access", "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access",
                     "src/Platform/Erp.Kernel.Infrastructure/ControlPlane/Migrations" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Mine(folder))!);
            Directory.CreateSymbolicLink(Mine(folder), Real(folder));
        }

        var kernel = Directory.CreateDirectory(Mine("src/Platform/Erp.Kernel.Infrastructure/Migrations")).FullName;
        foreach (var file in Directory.GetFiles(Real("src/Platform/Erp.Kernel.Infrastructure/Migrations"), "V*.sql"))
        {
            File.CreateSymbolicLink(Path.Combine(kernel, Path.GetFileName(file)), file);
        }

        File.WriteAllText(Path.Combine(kernel, $"V{version}__kernel__s163a_console_probe.sql"), $"""
            do $do$ begin
                if current_database() = '{TenantLogins.DatabaseName(failing)}' then
                    raise exception 'customer value ahmad.khan@example.pk CNIC 35202-1234567-1';
                end if;
            end $do$;
            """);
        return root;
    }

    [Fact]
    public async Task FR_ADM_PLT_05_a_release_over_production_is_asked_approved_by_another_person_run_by_the_host_and_logs_no_customer_value()
    {
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.fleet_runs set status = 'aborted', finished_at = now() where status in ('planned', 'approval', 'running', 'paused')", Ct);
        }

        var code = "fq" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);
        var capture = new Capture();
        await using var h = await PlatformHarness.StartOperationsAsync(fx, Ct, backups: false, ReleaseRoot("209912310900", code), s => s.AddSingleton<ILoggerProvider>(capture));
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, Ct);
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, Ct);
        var support = await h.PersonAsync(PlatformRoles.Support, Ct);

        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/fleet", support.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync("/api/platform/fleet/runs", new { failureLimitPercent = "10", maxParallel = "1" }, support.AccessToken, Ct)).Status);
        var noLimit = await h.PostConsoleAsync("/api/platform/fleet/runs", new { maxParallel = "1", backupFirst = false, tenantCodes = new[] { code } }, provisioning.AccessToken, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noLimit.Status);
        Assert.Equal(FleetErrors.LimitRequired, noLimit.Text("title"));

        var planned = await h.PostConsoleAsync("/api/platform/fleet/runs", new { failureLimitPercent = "50.5", maxParallel = "1", backupFirst = false, tenantCodes = new[] { code } }, provisioning.AccessToken, Ct);
        Assert.True(planned.Status == HttpStatusCode.Created, planned.Body);
        var runId = planned.Json.GetProperty("run").GetProperty("id").GetString()!;
        Assert.Equal(50.5m, planned.Json.GetProperty("run").GetProperty("failureLimitPercent").GetDecimal()); // exact decimal from text
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync($"/api/platform/fleet/runs/{runId}/start", new { reason = "" }, provisioning.AccessToken, Ct)).Status);
        var started = await h.PostConsoleAsync($"/api/platform/fleet/runs/{runId}/start", new { reason = "Release 1.1 to the first customer" }, provisioning.AccessToken, Ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        var requestId = started.Json.GetProperty("requestId").GetString()!;
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{requestId}/approve", new { note = "mine" }, provisioning.AccessToken, Ct)).Status);
        var approved = await h.PostConsoleAsync($"/api/platform/requests/{requestId}/approve", new { note = "go" }, admin.AccessToken, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        // The host runs the release in its background: wait for its end (the run's rows are the evidence, not a clock).
        JsonElement run = default;
        for (var i = 0; i < 300; i++)
        {
            run = (await h.GetConsoleAsync($"/api/platform/fleet/runs/{runId}", admin.AccessToken, Ct)).Json;
            if (run.GetProperty("status").GetString() is "completed" or "paused")
            {
                break;
            }

            await Task.Delay(200, Ct);
        }

        // 1 failed of 1 finished is 100 %, above the 50.5 % limit: the run stops after the batch (R-672).
        Assert.Equal("paused", run.GetProperty("status").GetString());
        Assert.Equal(FleetStopReasons.FailureLimit, run.GetProperty("stopReason").GetString());
        Assert.Equal(1, run.GetProperty("counts").GetProperty("maintenance").GetInt32());
        Assert.Equal(FleetErrors.FailureLimit, (await h.PostConsoleAsync($"/api/platform/fleet/runs/{runId}/resume", new { }, provisioning.AccessToken, Ct)).Text("title"));
        var listed = (await h.GetConsoleAsync("/api/platform/fleet/maintenance", support.AccessToken, Ct)).Json.EnumerateArray().ToList();
        var row = Assert.Single(listed, r => r.GetProperty("tenantCode").GetString() == code);
        Assert.Equal("migration_failed", row.GetProperty("errorCode").GetString());
        Assert.DoesNotContain("ahmad", row.GetProperty("errorText").GetString()!, StringComparison.Ordinal);

        using (var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(code), fx.Token(code)))
        using (var response = await client.GetAsync("/api/org/companies", Ct))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }

        // The capture works (the host logs warnings and above): a line written through the host's own logging arrives; the run's failure wrote none with a value.
        Probe(h.App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("fleet-test"), null);
        Assert.Contains(capture.Lines, l => l.Contains("log capture works", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Lines, l => l.Contains("ahmad", StringComparison.OrdinalIgnoreCase) || l.Contains("35202", StringComparison.Ordinal));

        // Hold by provisioning (an admin approves but does not retry or hold), then the run is abandoned so the next test can plan.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/fleet/tenants/{row.GetProperty("id").GetString()}/retry", new { }, admin.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/fleet/tenants/{row.GetProperty("id").GetString()}/hold", new { }, provisioning.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/fleet/runs/{runId}/abort", new { }, provisioning.AccessToken, Ct)).Status);
    }
}
