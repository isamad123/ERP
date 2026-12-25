using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.FileExchange;

/// <summary>
/// Scheduled file exchange and the connector manager (slice S1.74d; FR-KRN-INT-06, FR-ADM-INT-03; R-2070 to R-2078) through the real API, worker, import and export engines, a real folder and a real SFTP server:
/// a run is its owner and never more, a wrong file never reaches the records, an original is never lost or taken twice, and a stored credential goes to exactly the server it was given for.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FileExchangeTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/itg/file-exchanges";
    private const string Catalogue = "/api/itg/connector-catalogue";

    private static readonly string[] Groups = ["banks", "tax_portals", "e_invoicing", "biometric_devices", "messaging", "accounting_export", "file_exchange"];

    private readonly string _root = Directory.CreateTempSubdirectory("erp-exchange-").FullName;
    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Guid Company => _rig.Docs.Company;

    /// <summary>The customer's own folder.</summary>
    private string Own => Path.Combine(_root, _rig.Code);

    public async ValueTask InitializeAsync()
    {
        _rig = await ImportRig.StartAsync(fx, Ct, "fe");
        Directory.CreateDirectory(Path.Combine(Own, "in"));
        Directory.CreateDirectory(Path.Combine(Own, "out"));
        _rig.NewWorker(extra: s =>
        {
            s.RemoveAll<FileExchangeOptions>();
            s.AddSingleton(new FileExchangeOptions(_root));
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<Guid> PersonAsync(Guid? company, params string[] permissions)
    {
        var user = await _rig.Docs.UserAsync(Ct);
        var role = Guid.CreateVersion7();
        await _rig.ExecAsync("insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Exchange\"}', 'tenant', now(), $3, now(), $3)", Ct, role, "fe" + Guid.NewGuid().ToString("N")[..10], BaselineSeed.SystemUserId);
        await _rig.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, role, permissions);
        await _rig.ExecAsync("insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = 'all'", Ct, role);
        await _rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, 'test', current_date - 1, now(), $5, now(), $5)",
            Ct, Guid.CreateVersion7(), user, role, company, BaselineSeed.SystemUserId);
        return user;
    }

    private Task<Guid> SenderAsync() => PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "org.branches.read");

    private async Task<object> InboundAsync(bool autoCommit, string folder = "in", string pattern = "*.csv", Guid? connector = null, string? name = null, long? rowVersion = null) => new
    {
        name = name ?? "Users in " + Guid.NewGuid().ToString("N")[..8],
        companyId = Company,
        direction = "inbound",
        transport = connector is null ? "folder" : "sftp",
        connectorId = connector,
        folder,
        filePattern = pattern,
        templateId = await _rig.TemplateAsync("users", Ct),
        autoCommit,
        frequency = "hourly",
        runTime = "00:10",
        timeZone = "Asia/Karachi",
        rowVersion,
    };

    private object Outbound(string folder = "out", string source = "org.branches", string[]? columns = null, Guid? connector = null, string? name = null, long? rowVersion = null, Guid? company = null) => new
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
        runTime = "08:00",
        timeZone = "Asia/Karachi",
        rowVersion,
    };

    private async Task<Guid> CreateAsync(object body, Guid? by = null)
    {
        var answer = await _rig.PostJsonAsync(Base, body, Ct, by);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Text);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The five-minute job once, with every job it leads to.</summary>
    private async Task TickAsync()
    {
        await _rig.Jobs.QueueAsync("kernel.file_exchange", ct: Ct);
        await _rig.RunJobsAsync(Ct);
    }

    /// <summary>Makes the exchange due through the API and lets the worker finish what follows.</summary>
    private async Task RunAsync(Guid exchange, int ticks = 3, Guid? by = null)
    {
        _rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1)); // lists are newest first, and the test clock stands still
        var asked = await _rig.PostJsonAsync($"{Base}/{exchange}/run", null, Ct, by);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        for (var i = 0; i < ticks; i++)
        {
            await TickAsync();
        }
    }

    private async Task<List<JsonElement>> RunsAsync(Guid exchange, Guid? by = null) => [.. (await _rig.GetAsync($"{Base}/{exchange}/runs", Ct, by)).Json.EnumerateArray()];

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static async Task ExpectAsync(HttpStatusCode status, string error, Task<Documents.FileAnswer> call)
    {
        var answer = await call;
        Assert.True(answer.Status == status && answer.Text.Contains(error, StringComparison.Ordinal), $"expected {status} {error}, got {answer.Status}: {answer.Text}");
    }

    private Task<long> UsersAsync(string prefix) => _rig.ScalarAsync<long>("select count(*) from iam.users where username like $1 || '%'", Ct, prefix);

    // ------------------------------------------------------------------ inbound

    [Fact]
    public async Task FR_KRN_INT_06_an_inbound_file_without_errors_is_imported_and_archived_and_the_same_content_is_never_taken_twice()
    {
        var content = ImportRig.UsersCsv("fxa", 5);
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "staff.csv"), content, Ct);
        await File.WriteAllTextAsync(Path.Combine(Own, "in", "staff-2.csv.part"), "still being written", Ct);
        await File.WriteAllTextAsync(Path.Combine(Own, "in", "notes.txt"), "not ours", Ct);
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true));
        await RunAsync(exchange);

        Assert.Equal(5, await UsersAsync("fxa"));
        var run = Assert.Single(await RunsAsync(exchange));
        Assert.Equal(("done", "staff.csv", true), (Text(run, "status"), Text(run, "fileName"), run.GetProperty("archived").GetBoolean()));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), Text(run, "sha256"));

        // The original is moved, never deleted; what is not ours stays.
        var archived = Assert.Single(Directory.GetFiles(Path.Combine(Own, "in", "archive")));
        Assert.EndsWith("-staff.csv", archived, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllBytesAsync(archived, Ct));
        Assert.Equal(["notes.txt", "staff-2.csv.part"], Directory.GetFiles(Path.Combine(Own, "in")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // The kept copy is encrypted, and only its owner opens it, on the record.
        var file = $"{Base}/{exchange}/runs/{Text(run, "id")}/file";
        var own = await _rig.GetAsync(file, Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Text);
        Assert.Contains("fxa0001", own.Text, StringComparison.Ordinal);
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'itg.file_exchange_runs' and entity_id = $1", Ct, Guid.Parse(Text(run, "id")!)));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.file_exchange.not_yours", _rig.GetAsync(file, Ct, await _rig.Docs.UserAsync(Ct, "tenant_admin")));

        // The same content under another name is archived and not imported again.
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "staff-again.csv"), content, Ct);
        await RunAsync(exchange);
        Assert.Equal(["duplicate", "done"], (await RunsAsync(exchange)).Select(r => Text(r, "status")));
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from itg.import_batches where file_name like 'staff%'", Ct));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Own, "in", "archive")).Length);
    }

    [Fact]
    public async Task FR_ADM_LOC_03_a_rates_file_is_a_rate_source_written_whole_or_not_at_all_with_its_owners_right()
    {
        var code = "src_" + Guid.NewGuid().ToString("N")[..6];
        var type = (await _rig.PostJsonAsync("/api/ref/exchange-rate-types", new { code, name = new { en = "Source" } }, Ct)).Json.GetProperty("id").GetGuid();
        foreach (var currency in new[] { "XRA", "XRB" })
        {
            await _rig.PostJsonAsync("/api/ref/currencies", new { code = currency, name = new { en = currency }, symbol = currency, decimals = 2, isActive = true }, Ct);
        }

        object Body(bool? autoCommit, Guid? template = null) => new { name = "Rates " + Guid.NewGuid().ToString("N")[..8], companyId = Company, direction = "inbound", content = "exchange_rates", transport = "folder", folder = "in", filePattern = "rates*.csv", templateId = template, autoCommit, frequency = "daily", runTime = "18:00", timeZone = "Asia/Karachi" };
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.rates_need_commit", _rig.PostJsonAsync(Base, Body(null), Ct));
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.template_invalid", _rig.PostJsonAsync(Base, Body(true, await _rig.TemplateAsync("users", Ct)), Ct));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.file_exchange.rates_forbidden", _rig.PostJsonAsync(Base, Body(true), Ct, await PersonAsync(null, "itg.file_exchanges.manage", "itg.imports.manage")));

        var exchange = await CreateAsync(Body(true));
        Task<long> RatesAsync() => _rig.ScalarAsync<long>("select count(*) from ref.exchange_rates where rate_type_id = $1 and source = 'feed'", Ct, type);
        await File.WriteAllTextAsync(Path.Combine(Own, "in", "rates-1.csv"), $"rate_type,from,to,date,rate\n{code},XRA,XRB,2026-02-01,1.5\n{code},XRA,XRB,2026-02-02,-1\n", Ct);
        await RunAsync(exchange, ticks: 1);
        Assert.Equal(("failed", "errors.org.rate_file"), (Text(Assert.Single(await RunsAsync(exchange)), "status"), Text(Assert.Single(await RunsAsync(exchange)), "errorKey")));
        Assert.Equal(0, await RatesAsync());

        await File.WriteAllTextAsync(Path.Combine(Own, "in", "rates-2.csv"), $"rate_type,from,to,date,rate\n{code},XRA,XRB,2026-02-01,1.5\n{code},XRA,XRB,2026-02-02,1.6\n", Ct);
        await RunAsync(exchange, ticks: 1);
        Assert.Equal("done", Text((await RunsAsync(exchange))[0], "status"));
        Assert.Equal(2, await RatesAsync());
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Own, "in", "archive"), "*rates*").Length);
        Assert.Equal(0, (await _rig.GetAsync($"{Base}/{exchange}", Ct)).Json.GetProperty("consecutiveFailures").GetInt32());
    }

    [Fact]
    public async Task FR_KRN_INT_06_a_file_with_one_wrong_row_or_without_automatic_commit_waits_for_a_person_and_nothing_is_written()
    {
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "bad.csv"), ImportRig.UsersCsv("fxb", 4, 3), Ct);
        var automatic = await CreateAsync(await InboundAsync(autoCommit: true, pattern: "bad*.csv"));
        await RunAsync(automatic);
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "good.csv"), ImportRig.UsersCsv("fxc", 2), Ct);
        var manual = await CreateAsync(await InboundAsync(autoCommit: false, pattern: "good*.csv"));
        await RunAsync(manual);

        Assert.Equal("attention", Text(Assert.Single(await RunsAsync(automatic)), "status"));
        var waiting = Assert.Single(await RunsAsync(manual));
        Assert.Equal("attention", Text(waiting, "status"));
        Assert.Equal((0L, 0L), (await UsersAsync("fxb"), await UsersAsync("fxc")));
        await _rig.DispatchEventsAsync(Ct);
        Assert.Equal(2, await _rig.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'itg.file_exchange_attention'", Ct, _rig.Admin));

        // A person commits it in the import centre; the run then says so.
        await _rig.CommitAsync(Guid.Parse(Text(waiting, "importBatchId")!), Ct);
        await TickAsync();
        Assert.Equal("done", Text(Assert.Single(await RunsAsync(manual)), "status"));
        Assert.Equal(2, await UsersAsync("fxc"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_a_run_has_its_owners_rights_only_and_three_failures_pause_the_exchange_with_every_file_left_in_place()
    {
        var owner = await PersonAsync(null, "itg.file_exchanges.manage", "itg.imports.manage", "iam.users.create", "iam.users.read", "iam.users.update");
        var permitted = await _rig.PostJsonAsync(Base, await InboundAsync(autoCommit: true, pattern: "own*.csv"), Ct, owner);
        Assert.True(permitted.Status == HttpStatusCode.Created, permitted.Text);
        var exchange = permitted.Json.GetProperty("id").GetGuid();
        await _rig.ExecAsync("delete from iam.role_permissions where permission_id = (select id from iam.permissions where code = 'itg.imports.manage') and role_id in (select role_id from iam.user_roles where user_id = $1)", Ct, owner);
        await _rig.ExecAsync("update iam.users set updated_at = now(), row_version = row_version + 1 where id = $1", Ct, owner);
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "own.csv"), ImportRig.UsersCsv("fxd", 2), Ct);
        for (var i = 0; i < 3; i++)
        {
            await RunAsync(exchange, ticks: 1);
        }

        var runs = await RunsAsync(exchange);
        Assert.Equal(3, runs.Count);
        Assert.All(runs, r => Assert.Equal(("failed", "errors.access.forbidden"), (Text(r, "status"), Text(r, "errorKey"))));
        Assert.True(File.Exists(Path.Combine(Own, "in", "own.csv")));
        Assert.Equal(0, await UsersAsync("fxd"));
        var paused = (await _rig.GetAsync($"{Base}/{exchange}", Ct)).Json;
        Assert.Equal(("paused", "errors.file_exchange.too_many_failures"), (Text(paused, "status"), Text(paused, "pausedReason")));
        await ExpectAsync(HttpStatusCode.Conflict, "errors.file_exchange.not_active", _rig.PostJsonAsync($"{Base}/{exchange}/run", null, Ct));

        // A disabled owner runs nothing either.
        Assert.Equal(HttpStatusCode.OK, (await _rig.PostJsonAsync($"{Base}/{exchange}/resume", null, Ct)).Status);
        await _rig.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, owner);
        await RunAsync(exchange, ticks: 1);
        Assert.True(File.Exists(Path.Combine(Own, "in", "own.csv")));
        Assert.Equal(0, await UsersAsync("fxd"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_no_path_and_no_link_leads_out_of_the_customers_folder()
    {
        foreach (var folder in new[] { "../other", "/etc", "in/../../x", "in\\..\\x", "archive" })
        {
            await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.folder_invalid", _rig.PostJsonAsync(Base, Outbound(folder), Ct));
        }

        var outside = Directory.CreateDirectory(Path.Combine(_root, "another-customer")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(outside, "secret.csv"), ImportRig.UsersCsv("fxe", 2), Ct);
        Directory.CreateSymbolicLink(Path.Combine(Own, "linked"), outside);
        File.CreateSymbolicLink(Path.Combine(Own, "in", "linked.csv"), Path.Combine(outside, "secret.csv"));
        var byFolder = await CreateAsync(await InboundAsync(autoCommit: true, folder: "linked"));
        var byFile = await CreateAsync(await InboundAsync(autoCommit: true, pattern: "linked*"));
        await RunAsync(byFolder);
        await RunAsync(byFile);

        Assert.Equal("errors.file_exchange.folder_invalid", Text(Assert.Single(await RunsAsync(byFolder)), "errorKey"));
        Assert.Empty(await RunsAsync(byFile));
        Assert.Equal(0, await UsersAsync("fxe"));
        Assert.True(File.Exists(Path.Combine(outside, "secret.csv")));
    }

    [Fact]
    public async Task FR_KRN_INT_06_two_exchanges_on_one_folder_never_take_the_same_file()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Own, "shared")).FullName;
        var names = Enumerable.Range(0, 8).Select(i => $"fxr{i}.csv").ToList();
        for (var i = 0; i < names.Count; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, names[i]), ImportRig.UsersCsv($"fxr{i}x", 1), Ct);
        }

        // Both are due at the same moment, so the worker runs their steps side by side.
        var one = await CreateAsync(await InboundAsync(autoCommit: true, folder: "shared"));
        var two = await CreateAsync(await InboundAsync(autoCommit: true, folder: "shared", pattern: "fxr*.csv"));
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Base}/{one}/run", null, Ct)).Status);
        await RunAsync(two);

        List<JsonElement> runs = [.. await RunsAsync(one), .. await RunsAsync(two)];
        Assert.All(runs, r => Assert.Equal("done", Text(r, "status")));
        Assert.Equal(names, runs.Select(r => Text(r, "fileName")!).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.Equal(names.Count, await UsersAsync("fxr"));
    }

    /// <summary>One file taken by an exchange of its own. The folder is the test's own too: after a jump of 90 days the other tests' exchanges are due as well, and theirs take every file of "in".</summary>
    private async Task<JsonElement> TakeAsync(string prefix)
    {
        await File.WriteAllBytesAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(Own, "kept")).FullName, prefix + ".csv"), ImportRig.UsersCsv(prefix, 1), Ct);
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "kept", pattern: prefix + "*.csv"));
        await RunAsync(exchange);
        return Assert.Single(await RunsAsync(exchange));
    }

    private async Task PurgeAsync()
    {
        await _rig.Jobs.QueueAsync("kernel.export_expire", ct: Ct);
        await _rig.RunJobsAsync(Ct);
    }

    private static Guid ExchangeOf(JsonElement run) => Guid.Parse(Text(run, "exchangeId")!);

    private static string FileOf(JsonElement run) => $"{Base}/{Text(run, "exchangeId")}/runs/{Text(run, "id")}/file";

    private Task<string> StoredAsync(JsonElement run) =>
        _rig.ScalarAsync<string>("select f.storage_key from doc.files f join itg.file_exchange_runs r on r.archive_file_id = f.id where r.id = $1", Ct, Guid.Parse(Text(run, "id")!));

    [Fact]
    public async Task FR_KRN_INT_06_the_archive_copy_goes_after_its_90th_day_and_the_run_and_its_fingerprint_stay()
    {
        var held = await TakeAsync("fxl");
        await _rig.ExecAsync("update doc.files set legal_hold = true where id = (select archive_file_id from itg.file_exchange_runs where id = $1)", Ct, Guid.Parse(Text(held, "id")!));
        var plain = await TakeAsync("fxk");
        var key = await StoredAsync(plain);

        _rig.Docs.Clock.Advance(TimeSpan.FromDays(89)); // one day before
        await PurgeAsync();
        Assert.Equal(HttpStatusCode.OK, (await _rig.GetAsync(FileOf(plain), Ct)).Status);
        _rig.Docs.Clock.Advance(TimeSpan.FromDays(1)); // the last moment of its 90 days
        await PurgeAsync();
        Assert.Equal(HttpStatusCode.OK, (await _rig.GetAsync(FileOf(plain), Ct)).Status);
        _rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
        await PurgeAsync();

        await ExpectAsync(HttpStatusCode.Gone, "errors.file_exchange.no_archive", _rig.GetAsync(FileOf(plain), Ct));
        Assert.Null(await _rig.Docs.Store.GetAsync(key, Ct)); // the content itself, not only its row
        Assert.Equal(HttpStatusCode.OK, (await _rig.GetAsync(FileOf(held), Ct)).Status);
        var after = Assert.Single(await RunsAsync(ExchangeOf(plain)));
        Assert.Equal((false, "done", "fxk.csv", Text(plain, "sha256")), (after.GetProperty("archived").GetBoolean(), Text(after, "status"), Text(after, "fileName"), Text(after, "sha256")));

        // The same content comes again under another name: still known, so not imported again.
        await File.WriteAllBytesAsync(Path.Combine(Own, "kept", "fxk-again.csv"), ImportRig.UsersCsv("fxk", 1), Ct);
        await RunAsync(ExchangeOf(plain));
        Assert.Equal(["duplicate", "done"], (await RunsAsync(ExchangeOf(plain))).Select(r => Text(r, "status")));
        Assert.Equal(1, await UsersAsync("fxk"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_a_deletion_that_stopped_half_way_is_finished_by_the_next_run()
    {
        var runs = new[] { await TakeAsync("fxn"), await TakeAsync("fxo"), await TakeAsync("fxp") };
        var keys = new[] { await StoredAsync(runs[0]), await StoredAsync(runs[1]), await StoredAsync(runs[2]) };
        _rig.Docs.Clock.Advance(TimeSpan.FromDays(91));
        var store = new RefusingStore(new LocalFolderFileStore(_rig.Docs.Root), keys[1]);
        _rig.NewWorker(extra: s =>
        {
            s.RemoveAll<IFileStore>();
            s.AddSingleton<IFileStore>(store);
        });
        await PurgeAsync();

        // The second could not be deleted: the others are gone, and nothing says that this one is.
        Assert.Equal([false, true, false], await ArchivedAsync());
        Assert.Equal(keys[1], await StoredAsync(runs[1]));
        Assert.NotNull(await _rig.Docs.Store.GetAsync(keys[1], Ct));

        store.Refused = null;
        _rig.Docs.Clock.Advance(TimeSpan.FromDays(1));
        await PurgeAsync();
        Assert.Equal([false, false, false], await ArchivedAsync());
        Assert.All(keys, k => Assert.False(File.Exists(Path.Combine(_rig.Docs.Root, k))));

        async Task<List<bool>> ArchivedAsync()
        {
            var archived = new List<bool>();
            foreach (var run in runs)
            {
                archived.Add(Assert.Single(await RunsAsync(ExchangeOf(run))).GetProperty("archived").GetBoolean());
            }

            return archived;
        }
    }

    private sealed class RefusingStore(IFileStore inner, string refused) : IFileStore
    {
        public string? Refused { get; set; } = refused;

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken) => inner.PutAsync(key, content, cancellationToken);

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => inner.GetAsync(key, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => key == Refused ? throw new IOException("the store does not answer") : inner.DeleteAsync(key, cancellationToken);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => inner.ExistsAsync(key, cancellationToken);
    }

    [Fact]
    public async Task FR_KRN_INT_06_keeping_copies_longer_waits_for_a_second_administrator_a_shorter_time_applies_at_once()
    {
        const string Setting = "/api/cfg/settings/itg.file_exchange.archive_days";
        async Task<string?> DaysAsync() => await _rig.ScalarAsync<string?>("select value::text from cfg.setting_values where setting_key = 'itg.file_exchange.archive_days'", Ct);
        var second = await _rig.Docs.UserAsync(Ct, "tenant_admin");
        var recent = await TakeAsync("fxq");
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, (await _rig.PutJsonAsync(Setting, new { layer = "tenant", value = 365, reason = "keep longer" }, Ct)).Status);
            Assert.Null(await DaysAsync());

            Assert.Equal(HttpStatusCode.OK, (await _rig.PutJsonAsync(Setting, new { layer = "tenant", value = 5, reason = "keep shorter" }, Ct)).Status);
            Assert.Equal("5", await DaysAsync());
            _rig.Docs.Clock.Advance(TimeSpan.FromDays(6));
            await PurgeAsync();
            Assert.False(Assert.Single(await RunsAsync(ExchangeOf(recent))).GetProperty("archived").GetBoolean()); // copies already kept too

            // From 5 back to the shipped 90 is longer as well, whether set or reset; it applies once the second administrator approves.
            Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync(Setting + "/reset", new { layer = "tenant", reason = "back" }, Ct)).Status);
            var held = await _rig.PutJsonAsync(Setting, new { layer = "tenant", value = 90, reason = "as shipped" }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, held.Status);
            Assert.Equal("5", await DaysAsync());
            var approve = $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve";
            Assert.NotEqual(HttpStatusCode.OK, (await _rig.PostJsonAsync(approve, new { reason = "mine" }, Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _rig.PostJsonAsync(approve, new { reason = "agreed" }, Ct, second)).Status);
            Assert.Equal("90", await DaysAsync());
        }
        finally
        {
            await _rig.ExecAsync("delete from cfg.setting_values where setting_key = 'itg.file_exchange.archive_days'", Ct); // the class's tests share one customer
        }
    }

    // ------------------------------------------------------------------ outbound

    [Fact]
    public async Task FR_KRN_INT_06_an_outbound_file_is_the_owners_export_delivered_whole_and_archived()
    {
        var owner = await SenderAsync();
        var exchange = await CreateAsync(Outbound(), owner);
        await RunAsync(exchange, by: owner);
        await RunAsync(exchange, by: owner);

        var runs = await RunsAsync(exchange, owner);
        Assert.Equal(["done", "done"], runs.Select(r => Text(r, "status")));
        var delivered = Directory.GetFiles(Path.Combine(Own, "out"));
        Assert.Equal(runs.Select(r => Text(r, "fileName")).Order(StringComparer.Ordinal), delivered.Select(Path.GetFileName).Order(StringComparer.Ordinal)); // no half-written file, no name used twice
        foreach (var run in runs)
        {
            var content = await File.ReadAllBytesAsync(Path.Combine(Own, "out", Text(run, "fileName")!), Ct);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), Text(run, "sha256"));
            Assert.Contains("code", Encoding.UTF8.GetString(content), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from itg.export_jobs where id = $1 and created_by = $2", Ct, Guid.Parse(Text(run, "exportId")!), owner));
        }
    }

    [Fact]
    public async Task FR_KRN_INT_06_an_export_that_needs_a_person_is_refused_at_save_and_when_the_rule_comes_later()
    {
        var owner = await SenderAsync();
        var exchange = await CreateAsync(Outbound(), owner);
        await _rig.ExecAsync("insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'itg.export.approval_types', 'tenant', null, '[\"org.branches\"]'::jsonb, now(), $1, now(), $1)", Ct, BaselineSeed.SystemUserId);
        try
        {
            await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.needs_approval", _rig.PostJsonAsync(Base, Outbound(), Ct, owner));
            await RunAsync(exchange, by: owner);
            Assert.Equal(("failed", "errors.file_exchange.needs_approval"), (Text((await RunsAsync(exchange, owner))[0], "status"), Text((await RunsAsync(exchange, owner))[0], "errorKey")));
            Assert.Empty(Directory.GetFiles(Path.Combine(Own, "out")));
        }
        finally
        {
            await _rig.ExecAsync("delete from cfg.setting_values where setting_key = 'itg.export.approval_types'", Ct); // the class's tests share one customer
        }

        // A list the owner may not read is refused before anything is saved, and so is a sensitive field (an amount of the salary class).
        Assert.NotEqual(HttpStatusCode.Created, (await _rig.PostJsonAsync(Base, Outbound(source: "iam.users"), Ct, owner)).Status);
        var payroll = await PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "hrm.pay_groups.read");
        await _rig.ExecAsync("""
            insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), role_id, 'hrm.pay_groups', 'approval_threshold', 'read_only', now(), $2, now(), $2 from iam.user_roles where user_id = $1
            """, Ct, payroll, BaselineSeed.SystemUserId);
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.needs_reason", _rig.PostJsonAsync(Base, Outbound(source: "hrm.pay_groups", columns: ["code", "approvalThreshold"]), Ct, payroll));
    }

    [Fact]
    public async Task FR_KRN_INT_06_an_export_under_way_is_never_delivered_to_the_place_another_person_chose()
    {
        var (one, two) = (await SenderAsync(), await SenderAsync());
        var name = "Taken over " + Guid.NewGuid().ToString("N")[..6];
        var exchange = await CreateAsync(Outbound(name: name), one);
        await RunAsync(exchange, ticks: 1, by: one);
        Assert.Equal("exporting", Text(Assert.Single(await RunsAsync(exchange, one)), "status"));

        Directory.CreateDirectory(Path.Combine(Own, "elsewhere"));
        var version = (await _rig.GetAsync($"{Base}/{exchange}", Ct, two)).Json.GetProperty("rowVersion").GetInt64();
        var changed = await _rig.PutJsonAsync($"{Base}/{exchange}", Outbound("elsewhere", name: name, rowVersion: version), Ct, two);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Text);
        Assert.Equal(two, changed.Json.GetProperty("ownerId").GetGuid());
        await TickAsync();
        Assert.Equal(("failed", "errors.file_exchange.owner_changed"), (Text(Assert.Single(await RunsAsync(exchange, two)), "status"), Text(Assert.Single(await RunsAsync(exchange, two)), "errorKey")));
        Assert.Empty(Directory.GetFiles(Path.Combine(Own, "elsewhere")));
        await ExpectAsync(HttpStatusCode.Conflict, "errors.data.conflict", _rig.PutJsonAsync($"{Base}/{exchange}", Outbound(name: name, rowVersion: version), Ct, two));
    }

    [Fact]
    public async Task FR_KRN_INT_06_the_administration_needs_its_permission_for_the_exchanges_company()
    {
        var (companyB, _, _, _) = await _rig.UnitSetupAsync(Ct);
        var exchange = await CreateAsync(Outbound());
        var forB = await PersonAsync(companyB, "itg.file_exchanges.manage", "itg.exports.run", "org.branches.read");
        Assert.Empty((await _rig.GetAsync(Base, Ct, forB)).Json.EnumerateArray());
        await ExpectAsync(HttpStatusCode.NotFound, "errors.file_exchange.not_found", _rig.GetAsync($"{Base}/{exchange}", Ct, forB));
        await ExpectAsync(HttpStatusCode.NotFound, "errors.file_exchange.not_found", _rig.PostJsonAsync($"{Base}/{exchange}/run", null, Ct, forB));
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.invalid", _rig.PostJsonAsync(Base, Outbound(), Ct, forB));
        await CreateAsync(Outbound(company: companyB), forB);
        var plain = await PersonAsync(null, "itg.exports.run", "org.branches.read");
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", _rig.GetAsync(Base, Ct, plain));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", _rig.PostJsonAsync(Base, Outbound(), Ct, plain));
        Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'itg.file_exchanges' and entity_id = $1 and action = 'create'", Ct, exchange));
    }

    // ------------------------------------------------------------------ SFTP and the connector manager

    private SftpSetup Setup => new(fx.Options, fx.Secrets, _rig.Docs.Clock, fx.Migrations);

    private Task<Guid> ServerAsync(SftpHost host, string code = "bank", string? fingerprint = null) =>
        Setup.SetAsync(_rig.Code, code, "Bank server", SftpHost.Host, host.Port, SftpHost.User, fingerprint ?? host.Fingerprint, "key", host.PrivateKey, fx.Admin.Email, Ct);

    private async Task<string> CheckAsync(Guid connector)
    {
        _rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
        var asked = await _rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={connector}", null, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        await _rig.RunJobsAsync(Ct);
        var last = (await _rig.GetAsync($"{Catalogue}/sftp/events?connectorId={connector}", Ct)).Json.EnumerateArray().First();
        return Text(last, "outcome") + " " + Text(last, "errorKey");
    }

    [Fact]
    public async Task FR_KRN_INT_06_files_come_and_go_over_a_real_sftp_server_and_a_stopped_one_is_tried_again()
    {
        await using var sftp = await SftpHost.StartAsync(Ct);
        var server = await ServerAsync(sftp);
        Directory.CreateDirectory(Path.Combine(sftp.Home, "in"));
        Directory.CreateDirectory(Path.Combine(sftp.Home, "out"));
        await File.WriteAllBytesAsync(Path.Combine(sftp.Home, "in", "staff.csv"), ImportRig.UsersCsv("fxs", 3), Ct);
        var inbound = await CreateAsync(await InboundAsync(autoCommit: true, connector: server));
        await RunAsync(inbound);
        Assert.Equal("done", Text(Assert.Single(await RunsAsync(inbound)), "status"));
        Assert.Equal(3, await UsersAsync("fxs"));
        Assert.Empty(Directory.GetFiles(Path.Combine(sftp.Home, "in")));
        Assert.Single(Directory.GetFiles(Path.Combine(sftp.Home, "in", "archive")));

        var outbound = await CreateAsync(Outbound(connector: server));
        await RunAsync(outbound, ticks: 1);
        await sftp.DownAsync();
        await TickAsync();
        var waiting = Assert.Single(await RunsAsync(outbound));
        Assert.Equal(("exporting", 1, "errors.file_exchange.server_unreachable"), (Text(waiting, "status"), waiting.GetProperty("attempts").GetInt32(), Text(waiting, "errorKey")));
        await sftp.UpAsync(Ct);
        _rig.Docs.Clock.Advance(TimeSpan.FromMinutes(6));
        await TickAsync();
        var done = Assert.Single(await RunsAsync(outbound));
        Assert.Equal("done", Text(done, "status"));
        Assert.Equal(Text(done, "fileName"), Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(sftp.Home, "out")))));
    }

    [Fact]
    public async Task FR_KRN_INT_06_a_stored_credential_goes_only_to_the_server_the_operator_gave_it_for()
    {
        await using var sftp = await SftpHost.StartAsync(Ct);
        var server = await ServerAsync(sftp);
        Assert.Equal("ok ", await CheckAsync(server));

        // The credential is in the secret store only: not in the row, an answer or the change log.
        var secret = sftp.PrivateKey.Split('\n')[1];
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from itg.connectors where config::text like '%' || $1 || '%' or credentials_ref like '%' || $1 || '%'", Ct, secret));
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from aud.change_log where changes::text like '%' || $1 || '%'", Ct, secret));
        Assert.DoesNotContain(secret, (await _rig.GetAsync(Catalogue, Ct)).Text, StringComparison.Ordinal);

        // An impostor at the same address shows another key: refused before any sign-in.
        await sftp.ChangeHostKeyAsync(Ct);
        Assert.Equal("failed errors.file_exchange.host_key_changed", await CheckAsync(server));

        // A row changed by anyone but the operator's command is not used, whatever it says.
        await _rig.ExecAsync("update itg.connectors set config = config || jsonb_build_object('host', 'elsewhere.test'), updated_by = $2 where id = $1", Ct, server, _rig.Admin);
        Assert.Equal("not_configured errors.file_exchange.server_not_set", await CheckAsync(server));
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.connector_invalid", _rig.PostJsonAsync(Base, Outbound(connector: server), Ct));
        Assert.Contains("\"status\":\"error\"", (await _rig.GetAsync(Catalogue, Ct)).Text, StringComparison.Ordinal);

        // The operator sets it again with the new key, then switches it off, which forgets the credential.
        await Assert.ThrowsAsync<ArgumentException>(() => ServerAsync(sftp, fingerprint: "MD5:aa:bb"));
        Assert.True(await Setup.ClearAsync(_rig.Code, "bank", fx.Admin.Email, Ct));
        Assert.Equal(string.Empty, await fx.Secrets.GetAsync(SftpServers.CredentialReference(_rig.Code, server), Ct));
        Assert.Equal("not_configured errors.file_exchange.server_not_set", await CheckAsync(server));
    }

    [Fact]
    public async Task FR_ADM_INT_03_the_mail_check_signs_in_to_the_customers_own_server_and_sends_nothing()
    {
        var setup = new Erp.Kernel.Infrastructure.Notifications.Email.MailSetup(fx.Options, fx.Secrets, _rig.Docs.Clock, fx.Migrations);
        async Task<string> MailCheckAsync()
        {
            _rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
            var mail = (await _rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().SelectMany(g => g.GetProperty("connectors").EnumerateArray()).Single(c => Text(c, "code") == "email").GetProperty("instances")[0];
            Assert.DoesNotContain("not-to-be-shown", mail.GetRawText(), StringComparison.Ordinal);
            var query = mail.GetProperty("id").ValueKind == JsonValueKind.Null ? string.Empty : "?connectorId=" + Text(mail, "id");
            Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Catalogue}/email/check{query}", null, Ct)).Status);
            await _rig.RunJobsAsync(Ct);
            return Text((await _rig.GetAsync($"{Catalogue}/email/events{query}", Ct)).Json.EnumerateArray().First(), "outcome")!;
        }

        Assert.Equal("not_configured", await MailCheckAsync()); // no relay and no server of its own in this installation
        try
        {
            await using (var server = new Notifications.TestMailServer())
            {
                await setup.SetServerAsync(_rig.Code, "127.0.0.1", server.Port, "none", null, "it@acme.test", "not-to-be-shown", fx.Admin.Email, Ct);
                Assert.Equal("ok", await MailCheckAsync());
                Assert.Empty(server.Received);
            }

            Assert.Equal("failed", await MailCheckAsync()); // the server is gone
        }
        finally
        {
            await setup.ClearAsync(_rig.Code, fx.Admin.Email, Ct);
        }
    }

    [Fact]
    public async Task FR_ADM_INT_03_the_catalogue_lists_what_the_product_ships_by_group_with_its_form_last_run_and_checks()
    {
        await using var sftp = await SftpHost.StartAsync(Ct);
        var server = await ServerAsync(sftp, "ledger");
        var groups = (await _rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().ToDictionary(g => Text(g, "code")!, g => g.GetProperty("connectors").EnumerateArray().ToList());
        Assert.Equal(Groups, groups.Keys);
        Assert.All(Groups[..3], g => Assert.Empty(groups[g]));
        Assert.Equal("biometric_device", Text(Assert.Single(groups["biometric_devices"]), "code"));
        Assert.Equal("accounting_export", Text(Assert.Single(groups["accounting_export"]), "code"));
        Assert.Equal(["email", "push"], groups["messaging"].Select(c => Text(c, "code")));

        var kind = Assert.Single(groups["file_exchange"]);
        Assert.Contains(kind.GetProperty("fields").EnumerateArray(), f => Text(f, "name") == "credential" && Text(f, "type") == "secret");
        var instance = Assert.Single(kind.GetProperty("instances").EnumerateArray(), i => i.GetProperty("id").GetGuid() == server);
        Assert.True(instance.GetProperty("secretStored").GetBoolean());
        Assert.Equal(SftpHost.Host, Text(instance.GetProperty("values"), "host"));
        Assert.False(instance.GetProperty("values").TryGetProperty("credential", out _));

        // One check at a time, each one a line in the log and the newest beside the connector.
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={server}", null, Ct)).Status);
        await ExpectAsync(HttpStatusCode.Conflict, "errors.connector.check_waiting", _rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={server}", null, Ct));
        await _rig.RunJobsAsync(Ct);
        var after = (await _rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().Single(g => Text(g, "code") == "file_exchange").GetProperty("connectors")[0].GetProperty("instances").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == server);
        Assert.Equal("ok", Text(after.GetProperty("lastCheck"), "outcome"));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _rig.ExecAsync("update itg.connector_events set outcome = 'failed' where connector_id = $1", Ct, server));

        await ExpectAsync(HttpStatusCode.Conflict, "errors.connector.no_check", _rig.PostJsonAsync($"{Catalogue}/accounting_export/check", null, Ct));
        await ExpectAsync(HttpStatusCode.NotFound, "errors.connector.not_found", _rig.PostJsonAsync($"{Catalogue}/bank_of_nowhere/check", null, Ct));
        await ExpectAsync(HttpStatusCode.NotFound, "errors.connector.not_found", _rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={Guid.NewGuid()}", null, Ct));
        var reader = await PersonAsync(null, "itg.connectors.read");
        Assert.Equal(HttpStatusCode.OK, (await _rig.GetAsync(Catalogue, Ct, reader)).Status);
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", _rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={server}", null, Ct, reader));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", _rig.GetAsync(Catalogue, Ct, await PersonAsync(null, "org.branches.read")));
    }
}
