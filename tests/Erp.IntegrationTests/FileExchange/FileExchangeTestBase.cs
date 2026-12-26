using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.FileExchange;

/// <summary>What the file exchange tests share: a customer with the API, a worker with a shared folder of the test's own, people with chosen rights, and the exchanges themselves.</summary>
public abstract class FileExchangeTestBase(TenancyFixture fx, string prefix) : IAsyncLifetime
{
    protected const string Base = "/api/itg/file-exchanges";

    protected string Root { get; } = Directory.CreateTempSubdirectory("erp-exchange-").FullName;
    protected ImportRig Rig { get; private set; } = null!;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected Guid Company => Rig.Docs.Company;

    /// <summary>The customer's own folder.</summary>
    protected string Own => Path.Combine(Root, Rig.Code);

    public async ValueTask InitializeAsync()
    {
        Rig = await ImportRig.StartAsync(fx, Ct, prefix);
        Directory.CreateDirectory(Path.Combine(Own, "in"));
        Directory.CreateDirectory(Path.Combine(Own, "out"));
        Worker();
        await PauseLeftAsync();
    }

    /// <summary>The tests of a class share one customer: an exchange that an earlier test left active would take this test's files at the minute it is due (R-2469).</summary>
    protected Task PauseLeftAsync() => Rig.ExecAsync("update itg.file_exchanges set status = 'paused' where status = 'active'", Ct);

    /// <summary>The worker with the shared folder of this test, and what else a test puts in the place of the real thing.</summary>
    protected void Worker(Action<IServiceCollection>? extra = null) => Rig.NewWorker(extra: s =>
    {
        s.RemoveAll<FileExchangeOptions>();
        s.AddSingleton(new FileExchangeOptions(Root));
        extra?.Invoke(s);
    });

    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await Rig.DisposeAsync();
        Directory.Delete(Root, recursive: true);
    }

    // ------------------------------------------------------------------ helpers

    protected async Task<Guid> PersonAsync(Guid? company, params string[] permissions)
    {
        var user = await Rig.Docs.UserAsync(Ct);
        var role = Guid.CreateVersion7();
        await Rig.ExecAsync("insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Exchange\"}', 'tenant', now(), $3, now(), $3)", Ct, role, "fe" + Guid.NewGuid().ToString("N")[..10], BaselineSeed.SystemUserId);
        await Rig.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, role, permissions);
        await Rig.ExecAsync("insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = 'all'", Ct, role);
        await Rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, 'test', current_date - 1, now(), $5, now(), $5)",
            Ct, Guid.CreateVersion7(), user, role, company, BaselineSeed.SystemUserId);
        return user;
    }

    /// <summary>
    /// A run time half an hour away from now, whatever the time of day (R-2469): the tests start at the real time and move their clock by seconds, so an exchange with a fixed run time came due by itself in a test
    /// that started just before it, and ran once more than the test asked.
    /// </summary>
    protected string AwayFromNow => TimeZoneInfo.ConvertTime(Rig.Docs.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).AddMinutes(30).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    protected Task<Guid> SenderAsync() => PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "org.branches.read");

    protected async Task<object> InboundAsync(bool autoCommit, string folder = "in", string pattern = "*.csv", Guid? connector = null, string? name = null, long? rowVersion = null) => new
    {
        name = name ?? "Users in " + Guid.NewGuid().ToString("N")[..8],
        companyId = Company,
        direction = "inbound",
        transport = connector is null ? "folder" : "sftp",
        connectorId = connector,
        folder,
        filePattern = pattern,
        templateId = await Rig.TemplateAsync("users", Ct),
        autoCommit,
        frequency = "hourly",
        runTime = AwayFromNow,
        timeZone = "Asia/Karachi",
        rowVersion,
    };

    protected object Outbound(string folder = "out", string source = "org.branches", string[]? columns = null, Guid? connector = null, string? name = null, long? rowVersion = null, Guid? company = null) => new
    {
        name = name ?? "Branches out " + Guid.NewGuid().ToString("N")[..8],
        companyId = company ?? Company,
        direction = "outbound",
        transport = connector is null ? "folder" : "sftp",
        connectorId = connector,
        folder,
        fileName = "branches",
        source,
        format = "csv",
        columns = columns ?? ["code", "nameI18n"],
        language = "en",
        frequency = "daily",
        runTime = AwayFromNow,
        timeZone = "Asia/Karachi",
        rowVersion,
    };

    protected async Task<Guid> CreateAsync(object body, Guid? by = null)
    {
        var answer = await Rig.PostJsonAsync(Base, body, Ct, by);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Text);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The five-minute job once, with every job it leads to.</summary>
    protected async Task TickAsync()
    {
        await Rig.Jobs.QueueAsync("kernel.file_exchange", ct: Ct);
        await Rig.RunJobsAsync(Ct);
    }

    /// <summary>Makes the exchange due through the API and lets the worker finish what follows.</summary>
    protected async Task RunAsync(Guid exchange, int ticks = 3, Guid? by = null)
    {
        Rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1)); // lists are newest first, and the test clock stands still
        var asked = await Rig.PostJsonAsync($"{Base}/{exchange}/run", null, Ct, by);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        for (var i = 0; i < ticks; i++)
        {
            await TickAsync();
        }
    }

    protected async Task<List<JsonElement>> RunsAsync(Guid exchange, Guid? by = null) => [.. (await Rig.GetAsync($"{Base}/{exchange}/runs", Ct, by)).Json.EnumerateArray()];

    protected static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    protected static async Task ExpectAsync(HttpStatusCode status, string error, Task<Documents.FileAnswer> call)
    {
        var answer = await call;
        Assert.True(answer.Status == status && answer.Text.Contains(error, StringComparison.Ordinal), $"expected {status} {error}, got {answer.Status}: {answer.Text}");
    }

    protected Task<long> UsersAsync(string prefix) => Rig.ScalarAsync<long>("select count(*) from iam.users where username like $1 || '%'", Ct, prefix);

    /// <summary>One file taken by an exchange of its own. The folder is its own too: after a jump of 90 days every exchange of the test is due, and one over "in" takes every file there.</summary>
    protected async Task<JsonElement> TakeAsync(string prefix)
    {
        await File.WriteAllBytesAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(Own, "kept")).FullName, prefix + ".csv"), ImportRig.UsersCsv(prefix, 1), Ct);
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "kept", pattern: prefix + "*.csv"));
        await RunAsync(exchange);
        return Assert.Single(await RunsAsync(exchange));
    }

    protected async Task PurgeAsync()
    {
        await Rig.Jobs.QueueAsync("kernel.export_expire", ct: Ct);
        await Rig.RunJobsAsync(Ct);
    }

    protected static Guid ExchangeOf(JsonElement run) => Guid.Parse(Text(run, "exchangeId")!);

    protected static string FileOf(JsonElement run) => $"{Base}/{Text(run, "exchangeId")}/runs/{Text(run, "id")}/file";

    protected Task<string> StoredAsync(JsonElement run) =>
        Rig.ScalarAsync<string>("select f.storage_key from doc.files f join itg.file_exchange_runs r on r.archive_file_id = f.id where r.id = $1", Ct, Guid.Parse(Text(run, "id")!));

    protected SftpSetup Setup => new(fx.Options, fx.Secrets, Rig.Docs.Clock, fx.Migrations);
}
