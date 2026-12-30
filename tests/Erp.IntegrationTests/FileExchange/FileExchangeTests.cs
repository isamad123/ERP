using System.Net;
using System.Text.Json.Nodes;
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
public sealed class FileExchangeTests(TenancyFixture fx) : FileExchangeTestBase(fx, "fe")
{
    private readonly TenancyFixture _fx = fx;

    private const string Catalogue = "/api/itg/connector-catalogue";

    private static readonly string[] Groups = ["banks", "tax_portals", "e_invoicing", "biometric_devices", "messaging", "accounting_export", "file_exchange"];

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
        var own = await Rig.GetAsync(file, Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Text);
        Assert.Contains("fxa0001", own.Text, StringComparison.Ordinal);
        Assert.Equal(1, await Rig.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'itg.file_exchange_runs' and entity_id = $1", Ct, Guid.Parse(Text(run, "id")!)));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.file_exchange.not_yours", Rig.GetAsync(file, Ct, await Rig.Docs.UserAsync(Ct, "tenant_admin")));

        // The same content under another name is archived and not imported again.
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "staff-again.csv"), content, Ct);
        await RunAsync(exchange);
        Assert.Equal(["duplicate", "done"], (await RunsAsync(exchange)).Select(r => Text(r, "status")));
        Assert.Equal(1, await Rig.ScalarAsync<long>("select count(*) from itg.file_exchange_runs where exchange_id = $1 and import_batch_id is not null", Ct, exchange));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Own, "in", "archive")).Length);
    }

    [Fact]
    public async Task FR_ADM_LOC_03_a_rates_file_is_a_rate_source_written_whole_or_not_at_all_with_its_owners_right()
    {
        var code = "src_" + Guid.NewGuid().ToString("N")[..6];
        var type = (await Rig.PostJsonAsync("/api/ref/exchange-rate-types", new { code, name = new { en = "Source" } }, Ct)).Json.GetProperty("id").GetGuid();
        foreach (var currency in new[] { "XRA", "XRB" })
        {
            await Rig.PostJsonAsync("/api/ref/currencies", new { code = currency, name = new { en = currency }, symbol = currency, decimals = 2, isActive = true }, Ct);
        }

        object Body(bool? autoCommit, Guid? template = null) => new { name = "Rates " + Guid.NewGuid().ToString("N")[..8], companyId = Company, direction = "inbound", content = "exchange_rates", transport = "folder", folder = "in", filePattern = "rates*.csv", templateId = template, autoCommit, frequency = "daily", runTime = AwayFromNow, timeZone = "Asia/Karachi" };
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.rates_need_commit", Rig.PostJsonAsync(Base, Body(null), Ct));
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.template_invalid", Rig.PostJsonAsync(Base, Body(true, await Rig.TemplateAsync("users", Ct)), Ct));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.file_exchange.rates_forbidden", Rig.PostJsonAsync(Base, Body(true), Ct, await PersonAsync(null, "itg.file_exchanges.manage", "itg.imports.manage")));

        var exchange = await CreateAsync(Body(true));
        Task<long> RatesAsync() => Rig.ScalarAsync<long>("select count(*) from ref.exchange_rates where rate_type_id = $1 and source = 'feed'", Ct, type);
        await File.WriteAllTextAsync(Path.Combine(Own, "in", "rates-1.csv"), $"rate_type,from,to,date,rate\n{code},XRA,XRB,2026-02-01,1.5\n{code},XRA,XRB,2026-02-02,-1\n", Ct);
        await RunAsync(exchange, ticks: 1);
        Assert.Equal(("failed", "errors.org.rate_file"), (Text(Assert.Single(await RunsAsync(exchange)), "status"), Text(Assert.Single(await RunsAsync(exchange)), "errorKey")));
        Assert.Equal(0, await RatesAsync());

        await File.WriteAllTextAsync(Path.Combine(Own, "in", "rates-2.csv"), $"rate_type,from,to,date,rate\n{code},XRA,XRB,2026-02-01,1.5\n{code},XRA,XRB,2026-02-02,1.6\n", Ct);
        await RunAsync(exchange, ticks: 1);
        Assert.Equal("done", Text((await RunsAsync(exchange))[0], "status"));
        Assert.Equal(2, await RatesAsync());
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Own, "in", "archive"), "*rates*").Length);
        Assert.Equal(0, (await Rig.GetAsync($"{Base}/{exchange}", Ct)).Json.GetProperty("consecutiveFailures").GetInt32());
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
        await Rig.DispatchEventsAsync(Ct);
        Assert.Equal(2, await Rig.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'itg.file_exchange_attention'", Ct, Rig.Admin));

        // A person commits it in the import centre; the run then says so.
        await Rig.CommitAsync(Guid.Parse(Text(waiting, "importBatchId")!), Ct);
        await TickAsync();
        Assert.Equal("done", Text(Assert.Single(await RunsAsync(manual)), "status"));
        Assert.Equal(2, await UsersAsync("fxc"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_a_run_has_its_owners_rights_only_and_three_failures_pause_the_exchange_with_every_file_left_in_place()
    {
        var owner = await PersonAsync(null, "itg.file_exchanges.manage", "itg.imports.manage", "iam.users.create", "iam.users.read", "iam.users.update");
        var permitted = await Rig.PostJsonAsync(Base, await InboundAsync(autoCommit: true, pattern: "own*.csv"), Ct, owner);
        Assert.True(permitted.Status == HttpStatusCode.Created, permitted.Text);
        var exchange = permitted.Json.GetProperty("id").GetGuid();
        await Rig.ExecAsync("delete from iam.role_permissions where permission_id = (select id from iam.permissions where code = 'itg.imports.manage') and role_id in (select role_id from iam.user_roles where user_id = $1)", Ct, owner);
        await Rig.ExecAsync("update iam.users set updated_at = now(), row_version = row_version + 1 where id = $1", Ct, owner);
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
        var paused = (await Rig.GetAsync($"{Base}/{exchange}", Ct)).Json;
        Assert.Equal(("paused", "errors.file_exchange.too_many_failures"), (Text(paused, "status"), Text(paused, "pausedReason")));
        await ExpectAsync(HttpStatusCode.Conflict, "errors.file_exchange.not_active", Rig.PostJsonAsync($"{Base}/{exchange}/run", null, Ct));

        // A disabled owner runs nothing either.
        Assert.Equal(HttpStatusCode.OK, (await Rig.PostJsonAsync($"{Base}/{exchange}/resume", null, Ct)).Status);
        await Rig.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, owner);
        await RunAsync(exchange, ticks: 1);
        Assert.Equal(("failed", "errors.file_exchange.owner_inactive"), (Text((await RunsAsync(exchange))[0], "status"), Text((await RunsAsync(exchange))[0], "errorKey")));
        Assert.True(File.Exists(Path.Combine(Own, "in", "own.csv")));
        Assert.Equal(0, await UsersAsync("fxd"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_R_2469_an_exchange_left_by_an_earlier_test_takes_no_file_when_it_is_due()
    {
        var left = await CreateAsync(await InboundAsync(autoCommit: true));
        await PauseLeftAsync(); // as at the start of every test
        var file = Path.Combine(Own, "in", "ten-past.csv");
        await File.WriteAllBytesAsync(file, ImportRig.UsersCsv("fxt", 1), Ct);
        Rig.Docs.Clock.Advance(TimeSpan.FromMinutes(31)); // it runs every hour, half an hour away from now
        await TickAsync();
        Assert.True(File.Exists(file));
        Assert.Empty(await RunsAsync(left));

        // The next hour does take it once the exchange is active: this is what happened before.
        await ExpectAsync(HttpStatusCode.OK, "active", Rig.PostJsonAsync($"{Base}/{left}/resume", null, Ct));
        Rig.Docs.Clock.Advance(TimeSpan.FromMinutes(60));
        await TickAsync();
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task FR_KRN_INT_06_no_path_and_no_link_leads_out_of_the_customers_folder()
    {
        foreach (var folder in new[] { "../other", "/etc", "in/../../x", "in\\..\\x", "archive" })
        {
            await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.folder_invalid", Rig.PostJsonAsync(Base, Outbound(folder), Ct));
        }

        var outside = Directory.CreateDirectory(Path.Combine(Root, "another-customer")).FullName;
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
        Assert.Equal(HttpStatusCode.Accepted, (await Rig.PostJsonAsync($"{Base}/{one}/run", null, Ct)).Status);
        await RunAsync(two);

        List<JsonElement> runs = [.. await RunsAsync(one), .. await RunsAsync(two)];
        Assert.All(runs, r => Assert.Equal("done", Text(r, "status")));
        Assert.Equal(names, runs.Select(r => Text(r, "fileName")!).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.Equal(names.Count, await UsersAsync("fxr"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_the_archive_copy_goes_after_its_90th_day_and_the_run_and_its_fingerprint_stay()
    {
        var held = await TakeAsync("fxl");
        await Rig.ExecAsync("update doc.files set legal_hold = true where id = (select archive_file_id from itg.file_exchange_runs where id = $1)", Ct, Guid.Parse(Text(held, "id")!));
        var plain = await TakeAsync("fxk");
        var key = await StoredAsync(plain);

        Rig.Docs.Clock.Advance(TimeSpan.FromDays(89)); // one day before
        await PurgeAsync();
        Assert.Equal(HttpStatusCode.OK, (await Rig.GetAsync(FileOf(plain), Ct)).Status);
        Rig.Docs.Clock.Advance(TimeSpan.FromDays(1)); // the last moment of its 90 days
        await PurgeAsync();
        Assert.Equal(HttpStatusCode.OK, (await Rig.GetAsync(FileOf(plain), Ct)).Status);
        Rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
        await PurgeAsync();

        await ExpectAsync(HttpStatusCode.Gone, "errors.file_exchange.no_archive", Rig.GetAsync(FileOf(plain), Ct));
        Assert.Null(await Rig.Docs.Store.GetAsync(key, Ct)); // the content itself, not only its row
        Assert.Equal(HttpStatusCode.OK, (await Rig.GetAsync(FileOf(held), Ct)).Status);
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
        Rig.Docs.Clock.Advance(TimeSpan.FromDays(91));
        var store = new RefusingStore(new LocalFolderFileStore(Rig.Docs.Root), keys[1]);
        Worker(s =>
        {
            s.RemoveAll<IFileStore>();
            s.AddSingleton<IFileStore>(store);
        });
        await PurgeAsync();

        // The second could not be deleted: the others are gone, and nothing says that this one is.
        Assert.Equal([false, true, false], await ArchivedAsync());
        Assert.Equal(keys[1], await StoredAsync(runs[1]));
        Assert.NotNull(await Rig.Docs.Store.GetAsync(keys[1], Ct));

        store.Refused = null;
        Rig.Docs.Clock.Advance(TimeSpan.FromDays(1));
        await PurgeAsync();
        Assert.Equal([false, false, false], await ArchivedAsync());
        Assert.All(keys, k => Assert.False(File.Exists(Path.Combine(Rig.Docs.Root, k))));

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
    public async Task FR_KRN_INT_06_every_change_of_how_long_copies_are_kept_waits_for_a_second_administrator()
    {
        const string Setting = "/api/cfg/settings/itg.file_exchange.archive_days";
        async Task<string?> DaysAsync() => await Rig.ScalarAsync<string?>("select value::text from cfg.setting_values where setting_key = 'itg.file_exchange.archive_days'", Ct);
        var second = await Rig.Docs.UserAsync(Ct, "tenant_admin");
        var recent = await TakeAsync("fxq");
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, (await Rig.PutJsonAsync(Setting, new { layer = "tenant", value = 365, reason = "keep longer" }, Ct)).Status);
            var shorter = await Rig.PutJsonAsync(Setting, new { layer = "tenant", value = 5, reason = "keep shorter" }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, shorter.Status);
            Assert.Null(await DaysAsync());
            Rig.Docs.Clock.Advance(TimeSpan.FromDays(6));
            await PurgeAsync();
            Assert.True(Assert.Single(await RunsAsync(ExchangeOf(recent))).GetProperty("archived").GetBoolean()); // one person's wish deletes nothing

            var approve = $"/api/iam/maker-checker-requests/{shorter.Json.GetProperty("requestId").GetGuid()}/approve";
            Assert.NotEqual(HttpStatusCode.OK, (await Rig.PostJsonAsync(approve, new { reason = "mine" }, Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await Rig.PostJsonAsync(approve, new { reason = "agreed" }, Ct, second)).Status);
            Assert.Equal("5", await DaysAsync());
            await PurgeAsync();
            Assert.False(Assert.Single(await RunsAsync(ExchangeOf(recent))).GetProperty("archived").GetBoolean()); // copies already kept too

            Assert.Equal(HttpStatusCode.Accepted, (await Rig.PostJsonAsync(Setting + "/reset", new { layer = "tenant", reason = "back" }, Ct)).Status);
            Assert.Equal("5", await DaysAsync());
        }
        finally
        {
            await Rig.ExecAsync("delete from cfg.setting_values where setting_key = 'itg.file_exchange.archive_days'", Ct); // the class's tests share one customer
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
            Assert.Equal(1, await Rig.ScalarAsync<long>("select count(*) from itg.export_jobs where id = $1 and created_by = $2", Ct, Guid.Parse(Text(run, "exportId")!), owner));
        }
    }

    [Fact]
    public async Task FR_ADM_INT_05_R_2570_a_file_for_one_company_holds_no_row_of_another_and_an_unlimited_one_says_so()
    {
        var (other, _, _, _) = await Rig.UnitSetupAsync(Ct);
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        foreach (var (company, code) in new[] { (Company, "OWN" + tag), (other, "OTH" + tag) })
        {
            await Rig.ExecAsync("insert into org.branches (id, company_id, code, name_i18n, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, '{\"en\":\"Branch\"}', true, now(), $4, now(), $4)", Ct, Guid.CreateVersion7(), company, code, BaselineSeed.SystemUserId);
        }

        var owner = await SenderAsync();
        JsonNode Body(string folder, string filter, string source = "org.branches", string[]? columns = null)
        {
            Directory.CreateDirectory(Path.Combine(Own, folder));
            var body = JsonSerializer.SerializeToNode(Outbound(folder, source: source, columns: columns))!;
            body["query"] = JsonNode.Parse(filter);
            return body;
        }

        async Task<string> DeliveredAsync(Guid exchange, string folder)
        {
            await RunAsync(exchange, by: owner);
            Assert.Equal("done", Text((await RunsAsync(exchange, owner))[0], "status"));
            return await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(Own, folder))), Ct);
        }

        // The file itself is read: that is what a bank or a partner gets.
        var limited = await CreateAsync(Body("one", $$"""{"companyId":"{{Company}}"}"""), owner);
        var file = await DeliveredAsync(limited, "one");
        Assert.Contains("OWN" + tag, file, StringComparison.Ordinal);
        Assert.DoesNotContain("OTH" + tag, file, StringComparison.Ordinal);
        Assert.False((await Rig.GetAsync($"{Base}/{limited}", Ct, owner)).Json.GetProperty("allCompanies").GetBoolean());

        // Without the filter, or with an empty one, the file holds both, and the exchange says so.
        foreach (var (folder, filter) in new[] { ("all", "{}"), ("empty", """{"companyId":null}""") })
        {
            var all = await CreateAsync(Body(folder, filter), owner);
            Assert.True((await Rig.GetAsync($"{Base}/{all}", Ct, owner)).Json.GetProperty("allCompanies").GetBoolean());
            Assert.Contains("OTH" + tag, await DeliveredAsync(all, folder), StringComparison.Ordinal);
        }

        // Another company than the exchange's, twice with two spellings, or a list that shows a company and knows no such filter: refused, never dropped in silence.
        var admin = await PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "org.branches.read", "ntf.subscriptions.read", "org.companies.read");
        foreach (var body in new[]
        {
            Body("x", $$"""{"companyId":"{{other}}"}"""), Body("x", $$"""{"companyId":"{{Company}}","CompanyID":"{{other}}"}"""), Body("x", """{"companyId":["a"]}"""),
            Body("x", $$"""{"companyId":"{{Company}}"}""", "ntf.subscriptions", ["companyId"]), Body("x", $$"""{"companyId":"{{Company}}"}""", "org.companies", ["code"]),
        })
        {
            var refused = await Rig.PostJsonAsync(Base, body, Ct, admin);
            Assert.True(refused.Status == HttpStatusCode.BadRequest, $"{body.ToJsonString()}: {refused.Status} {refused.Text}");
        }

        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.company_filter", Rig.PostJsonAsync(Base, Body("x", $$"""{"companyId":"{{Company}}"}""", "ntf.subscriptions", ["companyId"]), Ct, admin));
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.company_filter", Rig.PostJsonAsync(Base, Body("x", $$"""{"companyId":"{{other}}"}"""), Ct, admin));

        // One that was saved before this rule stops at its next run and delivers nothing.
        await Rig.ExecAsync("update itg.file_exchanges set definition = jsonb_set(definition, '{query,companyId}', to_jsonb($2::text)) where id = $1", Ct, limited, other.ToString("D"));
        await RunAsync(limited, by: owner);
        Assert.Equal(("failed", "errors.file_exchange.company_filter"), (Text((await RunsAsync(limited, owner))[0], "status"), Text((await RunsAsync(limited, owner))[0], "errorKey")));
        Assert.Single(Directory.GetFiles(Path.Combine(Own, "one")));
    }

    [Fact]
    public async Task X3_R_3902_FR_KRN_INT_06_the_files_of_an_exchange_leave_the_names_of_people_out_also_of_one_made_before()
    {
        var owner = await PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "hrm.attendance_reports.read", "hrm.attendance_days.read", "hrm.employments.read", "hrm.persons.read");
        Directory.CreateDirectory(Path.Combine(Own, "roll"));
        var exchange = await CreateAsync(Outbound("roll", source: "hrm.rpt_att_muster_daily", columns: ["employeeNo", "firstName", "lastName"]), owner);
        Assert.Equal("""["employeeNo"]""", await Rig.ScalarAsync<string>("select definition->>'columns' from itg.file_exchanges where id = $1", Ct, exchange));
        await Rig.ExecAsync("update itg.file_exchanges set definition = jsonb_set(definition, '{columns}', '[\"firstName\", \"employeeNo\"]') where id = $1", Ct, exchange);
        await RunAsync(exchange, by: owner);
        var run = (await RunsAsync(exchange, owner))[0];
        Assert.True(Text(run, "status") == "done", run.GetRawText());
        var file = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(Own, "roll"))), Ct);
        Assert.True(file.Contains("employeeNo", StringComparison.Ordinal) && !file.Contains("firstName", StringComparison.Ordinal), file);
    }

    [Fact]
    public async Task FR_ADM_INT_05_R_2573_what_the_product_keeps_in_is_refused_at_save_and_at_the_next_run()
    {
        var owner = await PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "org.branches.read", "ntf.outbound_messages.read", "wf.workflow_tasks.read", "itg.webhook_deliveries.read", "itg.webhook_endpoints.read", "org.company_bank_accounts.read");
        foreach (var (source, column) in new[] { ("ntf.outbound_messages", "status"), ("wf.workflow_tasks", "status"), ("itg.webhook_endpoints", "secretRef"), ("org.company_bank_accounts", "iban") })
        {
            await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.kept_in", Rig.PostJsonAsync(Base, Outbound(source: source, columns: [column]), Ct, owner));
        }

        // A withheld column is no column of any list (R-2625).
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.export.column_unknown", Rig.PostJsonAsync(Base, Outbound(source: "itg.webhook_deliveries", columns: ["payload"]), Ct, owner));

        var exchange = await CreateAsync(Outbound(), owner);
        await Rig.ExecAsync("update itg.file_exchanges set source = 'ntf.outbound_messages', definition = jsonb_set(definition, '{columns}', '[\"status\"]') where id = $1", Ct, exchange);
        await RunAsync(exchange, by: owner);
        Assert.Equal(("failed", "errors.file_exchange.kept_in"), (Text((await RunsAsync(exchange, owner))[0], "status"), Text((await RunsAsync(exchange, owner))[0], "errorKey")));
        Assert.Empty(Directory.GetFiles(Path.Combine(Own, "out")));
        var view = (await Rig.GetAsync($"{Base}/{exchange}", Ct, owner)).Json; // R-2576: the page says why, before the third failure pauses it
        Assert.Equal(("active", "errors.file_exchange.kept_in"), (Text(view, "status"), Text(view, "lastErrorKey")));
        await Rig.ExecAsync("update itg.file_exchanges set source = 'org.branches', definition = jsonb_set(definition, '{columns}', '[\"code\"]') where id = $1", Ct, exchange);
        await RunAsync(exchange, by: owner);
        Assert.Null(Text((await Rig.GetAsync($"{Base}/{exchange}", Ct, owner)).Json, "lastErrorKey"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_an_export_that_needs_a_person_is_refused_at_save_and_when_the_rule_comes_later()
    {
        var owner = await SenderAsync();
        var exchange = await CreateAsync(Outbound(), owner);
        await Rig.ExecAsync("insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'itg.export.approval_types', 'tenant', null, '[\"org.branches\"]'::jsonb, now(), $1, now(), $1)", Ct, BaselineSeed.SystemUserId);
        try
        {
            await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.needs_approval", Rig.PostJsonAsync(Base, Outbound(), Ct, owner));
            await RunAsync(exchange, by: owner);
            Assert.Equal(("failed", "errors.file_exchange.needs_approval"), (Text((await RunsAsync(exchange, owner))[0], "status"), Text((await RunsAsync(exchange, owner))[0], "errorKey")));
            Assert.Empty(Directory.GetFiles(Path.Combine(Own, "out")));
        }
        finally
        {
            await Rig.ExecAsync("delete from cfg.setting_values where setting_key = 'itg.export.approval_types'", Ct); // the class's tests share one customer
        }

        // A list the owner may not read is refused before anything is saved, and so is a sensitive field (an amount of the salary class).
        Assert.NotEqual(HttpStatusCode.Created, (await Rig.PostJsonAsync(Base, Outbound(source: "iam.users"), Ct, owner)).Status);
        var payroll = await PersonAsync(null, "itg.file_exchanges.manage", "itg.exports.run", "hrm.pay_groups.read");
        await Rig.ExecAsync("""
            insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), role_id, 'hrm.pay_groups', 'approval_threshold', 'read_only', now(), $2, now(), $2 from iam.user_roles where user_id = $1
            """, Ct, payroll, BaselineSeed.SystemUserId);
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.needs_reason", Rig.PostJsonAsync(Base, Outbound(source: "hrm.pay_groups", columns: ["code", "approvalThreshold"]), Ct, payroll));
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
        var version = (await Rig.GetAsync($"{Base}/{exchange}", Ct, two)).Json.GetProperty("rowVersion").GetInt64();
        var changed = await Rig.PutJsonAsync($"{Base}/{exchange}", Outbound("elsewhere", name: name, rowVersion: version), Ct, two);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Text);
        Assert.Equal(two, changed.Json.GetProperty("ownerId").GetGuid());
        await TickAsync();
        Assert.Equal(("failed", "errors.file_exchange.owner_changed"), (Text(Assert.Single(await RunsAsync(exchange, two)), "status"), Text(Assert.Single(await RunsAsync(exchange, two)), "errorKey")));
        Assert.Empty(Directory.GetFiles(Path.Combine(Own, "elsewhere")));
        await ExpectAsync(HttpStatusCode.Conflict, "errors.data.conflict", Rig.PutJsonAsync($"{Base}/{exchange}", Outbound(name: name, rowVersion: version), Ct, two));
    }

    [Fact]
    public async Task FR_KRN_INT_06_H2_the_administration_needs_its_permission_for_all_companies_because_a_folder_belongs_to_none()
    {
        var (companyB, _, _, _) = await Rig.UnitSetupAsync(Ct);
        var exchange = await CreateAsync(Outbound());
        string[] rights = ["itg.file_exchanges.manage", "itg.exports.run", "org.branches.read", "itg.imports.manage", "iam.users.create", "iam.users.read", "iam.users.update"];
        var plain = await PersonAsync(null, "itg.exports.run", "org.branches.read");
        foreach (var refused in new[] { await PersonAsync(companyB, rights), plain })
        {
            await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.GetAsync(Base, Ct, refused));
            await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.GetAsync($"{Base}/{exchange}", Ct, refused));
            await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.PostJsonAsync($"{Base}/{exchange}/run", null, Ct, refused));
            await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.PostJsonAsync(Base, Outbound(company: companyB), Ct, refused));
        }

        // The right is asked again at every run: an owner whose role was narrowed to one company takes nothing any more.
        var owner = await PersonAsync(null, rights);
        await File.WriteAllBytesAsync(Path.Combine(Own, "in", "narrowed.csv"), ImportRig.UsersCsv("fxw", 1), Ct);
        var inbound = await CreateAsync(await InboundAsync(autoCommit: true, pattern: "narrowed*.csv"), owner);
        await Rig.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, owner, companyB);
        await Rig.ExecAsync("update iam.users set updated_at = now(), row_version = row_version + 1 where id = $1", Ct, owner);
        await RunAsync(inbound, ticks: 1);
        Assert.Equal("errors.file_exchange.owner_forbidden", Text(Assert.Single(await RunsAsync(inbound)), "errorKey"));
        Assert.True(File.Exists(Path.Combine(Own, "in", "narrowed.csv")));
        Assert.Equal(0, await UsersAsync("fxw"));
    }

    // ------------------------------------------------------------------ SFTP and the connector manager

    private Task<Guid> ServerAsync(SftpHost host, string code = "bank", string? fingerprint = null) =>
        Setup.SetAsync(Rig.Code, code, "Bank server", SftpHost.Host, host.Port, SftpHost.User, fingerprint ?? host.Fingerprint, "key", host.PrivateKey, _fx.Admin.Email, Ct);

    private async Task<string> CheckAsync(Guid connector)
    {
        Rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
        var asked = await Rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={connector}", null, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Text);
        await Rig.RunJobsAsync(Ct);
        var last = (await Rig.GetAsync($"{Catalogue}/sftp/events?connectorId={connector}", Ct)).Json.EnumerateArray().First();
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
        Rig.Docs.Clock.Advance(TimeSpan.FromMinutes(6));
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
        Assert.Equal(0, await Rig.ScalarAsync<long>("select count(*) from itg.connectors where config::text like '%' || $1 || '%' or credentials_ref like '%' || $1 || '%'", Ct, secret));
        Assert.Equal(0, await Rig.ScalarAsync<long>("select count(*) from aud.change_log where changes::text like '%' || $1 || '%'", Ct, secret));
        Assert.DoesNotContain(secret, (await Rig.GetAsync(Catalogue, Ct)).Text, StringComparison.Ordinal);

        // An impostor at the same address shows another key: refused before any sign-in.
        await sftp.ChangeHostKeyAsync(Ct);
        Assert.Equal("failed errors.file_exchange.host_key_changed", await CheckAsync(server));

        // A row changed by anyone but the operator's command is not used, whatever it says.
        await Rig.ExecAsync("update itg.connectors set config = config || jsonb_build_object('host', 'elsewhere.test'), updated_by = $2 where id = $1", Ct, server, Rig.Admin);
        Assert.Equal("not_configured errors.file_exchange.server_not_set", await CheckAsync(server));
        await ExpectAsync(HttpStatusCode.BadRequest, "errors.file_exchange.connector_invalid", Rig.PostJsonAsync(Base, Outbound(connector: server), Ct));
        Assert.Contains("\"status\":\"error\"", (await Rig.GetAsync(Catalogue, Ct)).Text, StringComparison.Ordinal);

        // The operator sets it again with the new key, then switches it off, which forgets the credential.
        await Assert.ThrowsAsync<ArgumentException>(() => ServerAsync(sftp, fingerprint: "MD5:aa:bb"));
        Assert.True(await Setup.ClearAsync(Rig.Code, "bank", _fx.Admin.Email, Ct));
        Assert.Equal(string.Empty, await _fx.Secrets.GetAsync(SftpServers.CredentialReference(Rig.Code, server), Ct));
        Assert.Equal("not_configured errors.file_exchange.server_not_set", await CheckAsync(server));
    }

    [Fact]
    public async Task FR_ADM_INT_03_the_mail_check_signs_in_to_the_customers_own_server_and_sends_nothing()
    {
        var setup = new Erp.Kernel.Infrastructure.Notifications.Email.MailSetup(_fx.Options, _fx.Secrets, Rig.Docs.Clock, _fx.Migrations);
        async Task<string> MailCheckAsync()
        {
            Rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
            var mail = (await Rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().SelectMany(g => g.GetProperty("connectors").EnumerateArray()).Single(c => Text(c, "code") == "email").GetProperty("instances")[0];
            Assert.DoesNotContain("not-to-be-shown", mail.GetRawText(), StringComparison.Ordinal);
            var query = mail.GetProperty("id").ValueKind == JsonValueKind.Null ? string.Empty : "?connectorId=" + Text(mail, "id");
            Assert.Equal(HttpStatusCode.Accepted, (await Rig.PostJsonAsync($"{Catalogue}/email/check{query}", null, Ct)).Status);
            await Rig.RunJobsAsync(Ct);
            return Text((await Rig.GetAsync($"{Catalogue}/email/events{query}", Ct)).Json.EnumerateArray().First(), "outcome")!;
        }

        Assert.Equal("not_configured", await MailCheckAsync()); // no relay and no server of its own in this installation
        try
        {
            await using (var server = new Notifications.TestMailServer())
            {
                await setup.SetServerAsync(Rig.Code, "127.0.0.1", server.Port, "none", null, "it@acme.test", "not-to-be-shown", _fx.Admin.Email, Ct);
                Assert.Equal("ok", await MailCheckAsync());
                Assert.Empty(server.Received);
            }

            Assert.Equal("failed", await MailCheckAsync()); // the server is gone
        }
        finally
        {
            await setup.ClearAsync(Rig.Code, _fx.Admin.Email, Ct);
        }
    }

    [Fact]
    public async Task FR_ADM_INT_03_the_catalogue_lists_what_the_product_ships_by_group_with_its_form_last_run_and_checks()
    {
        await using var sftp = await SftpHost.StartAsync(Ct);
        var server = await ServerAsync(sftp, "ledger");
        var groups = (await Rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().ToDictionary(g => Text(g, "code")!, g => g.GetProperty("connectors").EnumerateArray().ToList());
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
        Assert.Equal(HttpStatusCode.Accepted, (await Rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={server}", null, Ct)).Status);
        await ExpectAsync(HttpStatusCode.Conflict, "errors.connector.check_waiting", Rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={server}", null, Ct));
        await Rig.RunJobsAsync(Ct);
        var after = (await Rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().Single(g => Text(g, "code") == "file_exchange").GetProperty("connectors")[0].GetProperty("instances").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == server);
        Assert.Equal("ok", Text(after.GetProperty("lastCheck"), "outcome"));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Rig.ExecAsync("update itg.connector_events set outcome = 'failed' where connector_id = $1", Ct, server));

        await ExpectAsync(HttpStatusCode.Conflict, "errors.connector.no_check", Rig.PostJsonAsync($"{Catalogue}/accounting_export/check", null, Ct));
        await ExpectAsync(HttpStatusCode.NotFound, "errors.connector.not_found", Rig.PostJsonAsync($"{Catalogue}/bank_of_nowhere/check", null, Ct));
        await ExpectAsync(HttpStatusCode.NotFound, "errors.connector.not_found", Rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={Guid.NewGuid()}", null, Ct));
        var reader = await PersonAsync(null, "itg.connectors.read");
        Assert.Equal(HttpStatusCode.OK, (await Rig.GetAsync(Catalogue, Ct, reader)).Status);
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.PostJsonAsync($"{Catalogue}/sftp/check?connectorId={server}", null, Ct, reader));
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.GetAsync(Catalogue, Ct, await PersonAsync(null, "org.branches.read")));
    }
}
