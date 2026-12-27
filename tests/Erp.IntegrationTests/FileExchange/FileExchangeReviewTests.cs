using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.FileExchange;

/// <summary>
/// The findings of the fresh review of S1.74d part d1 (docs/reviews/S1.74-review.md; rulings R-2087 to R-2089), one test each: no file leaves the folder unsaid, a claimed file is the archived one, the folder is
/// checked at every step, failures are counted by run and reach somebody who can act, a pause stops what is under way, and a kept copy asks for the right it was made with.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FileExchangeReviewTests(TenancyFixture fx) : FileExchangeTestBase(fx, "fr")
{
    private const string NotImported = "itg.file_exchange_not_imported";
    private const string Attention = "itg.file_exchange_attention";

    private readonly TenancyFixture _fx = fx;

    /// <summary>A folder of the test's own: the tests share a customer, and the exchanges of others come due as the clock moves on.</summary>
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(Own, name)).FullName;

    private static Task PutAsync(string folder, string name, byte[] content) => File.WriteAllBytesAsync(Path.Combine(folder, name), content, Ct);

    private static List<string?> Names(string folder) => [.. Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)];

    private static List<string> Archived(string folder) => Directory.Exists(Path.Combine(folder, "archive")) ? [.. Directory.GetFiles(Path.Combine(folder, "archive")).Order(StringComparer.Ordinal)] : [];

    private static (string?, string?) End(JsonElement run) => (Text(run, "status"), Text(run, "errorKey"));

    private async Task<(int Failures, string? Status)> ExchangeAsync(Guid id)
    {
        var e = (await Rig.GetAsync($"{Base}/{id}", Ct)).Json;
        return (e.GetProperty("consecutiveFailures").GetInt32(), Text(e, "status"));
    }

    private async Task<long> NoticesAsync(string code, Guid person)
    {
        await Rig.DispatchEventsAsync(Ct);
        return await Rig.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = $2", Ct, person, code);
    }

    /// <summary>A person with the rights to run an exchange of people's files, whose notices are nobody else's.</summary>
    private Task<Guid> ImporterAsync() => PersonAsync(null, "itg.file_exchanges.manage", "itg.imports.manage", "iam.users.create", "iam.users.read", "iam.users.update");

    private async Task LoseAsync(Guid person, string permission)
    {
        await Rig.ExecAsync("delete from iam.role_permissions where permission_id = (select id from iam.permissions where code = $2) and role_id in (select role_id from iam.user_roles where user_id = $1)", Ct, person, permission);
        await Rig.ExecAsync("update iam.users set updated_at = now(), row_version = row_version + 1 where id = $1", Ct, person);
    }

    // ------------------------------------------------------------------ H1

    [Fact]
    public async Task FR_KRN_INT_06_H1_a_scanner_that_does_not_answer_leaves_every_file_where_it_is_and_the_next_run_takes_them()
    {
        var scanner = new HookedScanner { Down = true };
        Worker(s => s.Replace(ServiceDescriptor.Singleton<IVirusScanner>(scanner)));
        var folder = Folder("scan");
        await PutAsync(folder, "a.csv", ImportRig.UsersCsv("fra", 1));
        await PutAsync(folder, "b.csv", ImportRig.UsersCsv("frb", 1));
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "scan"));
        await RunAsync(exchange);

        Assert.Equal(("failed", "errors.import.not_scanned"), End(Assert.Single(await RunsAsync(exchange))));
        Assert.Equal(["a.csv", "b.csv"], Names(folder));
        Assert.Empty(Archived(folder));
        Assert.Equal((1, "active"), await ExchangeAsync(exchange));

        scanner.Down = false;
        await RunAsync(exchange);
        Assert.Equal((1L, 1L), (await UsersAsync("fra"), await UsersAsync("frb")));
        Assert.Empty(Names(folder));
        Assert.Equal((0, "active"), await ExchangeAsync(exchange));
    }

    [Fact]
    public async Task FR_ADM_LOC_03_H1_a_rates_file_stays_too_while_the_scanner_does_not_answer()
    {
        Worker(s => s.Replace(ServiceDescriptor.Singleton<IVirusScanner>(new HookedScanner { Down = true })));
        var folder = Folder("rates");
        await PutAsync(folder, "r.csv", Encoding.UTF8.GetBytes("rate_type,from,to,date,rate\n"));
        var exchange = await CreateAsync(new { name = "Rates down", companyId = Company, direction = "inbound", content = "exchange_rates", transport = "folder", folder = "rates", filePattern = "*.csv", autoCommit = true, frequency = "daily", runTime = AwayFromNow, timeZone = "Asia/Karachi" });
        await RunAsync(exchange, ticks: 1);
        Assert.Equal(("failed", "errors.import.not_scanned"), End(Assert.Single(await RunsAsync(exchange))));
        Assert.Equal(["r.csv"], Names(folder));
    }

    [Fact]
    public async Task FR_KRN_INT_06_H1_a_file_its_sender_replaces_meanwhile_is_taken_by_the_next_run_and_the_archive_holds_what_was_read()
    {
        var folder = Folder("swap");
        var (first, second) = (ImportRig.UsersCsv("frc", 2), ImportRig.UsersCsv("frd", 3));
        var once = false;
        Worker(s => s.Replace(ServiceDescriptor.Singleton<IVirusScanner>(new HookedScanner
        {
            Meanwhile = () =>
            {
                if (!once)
                {
                    once = true;
                    File.WriteAllBytes(Path.Combine(folder, "p.csv.part"), second);
                    File.Move(Path.Combine(folder, "p.csv.part"), Path.Combine(folder, "p.csv"), overwrite: true); // as the runbook advises
                }
            },
        })));
        await PutAsync(folder, "p.csv", first);
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "swap"));
        await RunAsync(exchange);

        Assert.Equal((2L, 0L), (await UsersAsync("frc"), await UsersAsync("frd")));
        Assert.Equal(first, await File.ReadAllBytesAsync(Assert.Single(Archived(folder)), Ct));
        Assert.Equal(["p.csv"], Names(folder));
        await RunAsync(exchange);
        Assert.Equal(3, await UsersAsync("frd"));
        Assert.Equal(["p.csv", "p.csv"], (await RunsAsync(exchange)).Select(r => Text(r, "fileName")));
        Assert.Equal(2, Archived(folder).Count);
    }

    [Fact]
    public async Task FR_KRN_INT_06_H1_L1_the_owner_hears_of_every_refused_file_and_three_wrong_files_are_one_failed_run()
    {
        var owner = await ImporterAsync();
        var folder = Folder("wrong");
        for (var i = 0; i < 3; i++)
        {
            await PutAsync(folder, $"w{i}.csv", Encoding.UTF8.GetBytes($"what,is,this\n1,2,{i}\n"));
        }

        await PutAsync(folder, "x.csv", ImportRig.UsersCsv("fre", 1));
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "wrong"), owner);
        await RunAsync(exchange);

        var runs = await RunsAsync(exchange);
        Assert.Equal(3, runs.Count(r => End(r) == ("failed", "errors.import.header_missing")));
        Assert.Equal(1, await UsersAsync("fre")); // the good one is not held up
        Assert.Equal((1, "active"), await ExchangeAsync(exchange)); // and does not hide that this run failed
        Assert.Equal(1, await NoticesAsync(NotImported, owner));

        // One wrong file, long before three failures in a row: said as well.
        await PutAsync(folder, "w9.csv", Encoding.UTF8.GetBytes("what,is,this\n1,2,9\n"));
        await RunAsync(exchange);
        Assert.Equal((2, "active"), await ExchangeAsync(exchange));
        Assert.Equal(2, await NoticesAsync(NotImported, owner));
        await PutAsync(folder, "y.csv", ImportRig.UsersCsv("frf", 1));
        await RunAsync(exchange);
        Assert.Equal((0, "active"), await ExchangeAsync(exchange));
    }

    [Fact]
    public async Task S187_FR_KRN_INT_06_FR_KRN_INT_03_a_file_with_a_column_the_template_leaves_out_waits_for_a_person_instead_of_losing_it()
    {
        // The customer's own template reads every column of the users file but one.
        var own = Guid.CreateVersion7();
        await Rig.ExecAsync("""
            insert into itg.import_templates (id, code, name_i18n, entity_type, format, mapping, version, mode, is_default, is_active, created_at, created_by, updated_at, updated_by, row_version)
            select $1, 'less' || left(replace($1::text, '-', ''), 20), name_i18n, entity_type, format,
                   jsonb_set(mapping, '{columns}', (select jsonb_agg(c) from jsonb_array_elements(mapping->'columns') c where c->>'field' <> 'access_valid_to')), 1, mode, false, true, now(), created_by, now(), created_by, 1
            from itg.import_templates where code = 'default.users'
            """, Ct, own);
        var folder = Folder("less");
        await PutAsync(folder, "l.csv", ImportRig.UsersCsv("frl", 1));
        var body = JsonSerializer.SerializeToNode(await InboundAsync(autoCommit: true, folder: "less"))!;
        body["templateId"] = own;
        var exchange = await CreateAsync(body);
        await RunAsync(exchange);
        Assert.Equal("attention", Text(Assert.Single(await RunsAsync(exchange)), "status"));
        Assert.Equal(0, await UsersAsync("frl"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_H1_a_file_claimed_by_a_worker_that_stopped_is_taken_up_again_under_its_own_name()
    {
        var folder = Folder("stopped");
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "stopped", pattern: "s*.csv"));
        await PutAsync(folder, FileExchangeRules.ClaimName("s1.csv", exchange), ImportRig.UsersCsv("frg", 1));
        await PutAsync(folder, FileExchangeRules.ClaimName("other.csv", exchange), ImportRig.UsersCsv("frh", 1)); // fits no longer
        await PutAsync(folder, FileExchangeRules.ClaimName("s2.csv", Guid.NewGuid()), ImportRig.UsersCsv("fri", 1)); // another exchange's
        await RunAsync(exchange);
        Assert.Equal(("done", "s1.csv"), (Text(Assert.Single(await RunsAsync(exchange)), "status"), Text(Assert.Single(await RunsAsync(exchange)), "fileName")));
        Assert.EndsWith("-s1.csv", Assert.Single(Archived(folder)), StringComparison.Ordinal);
        Assert.Contains("other.csv", Names(folder));
        Assert.Equal(2, Names(folder).Count);
        Assert.Equal((1L, 0L), (await UsersAsync("frg"), await UsersAsync("fri")));
    }

    // ------------------------------------------------------------------ M1, L2

    [Fact]
    public async Task FR_KRN_INT_06_M1_a_folder_swapped_for_a_link_after_it_was_opened_reaches_nothing_of_another_customer()
    {
        var mine = Folder("open");
        await PutAsync(mine, "p.csv", [1, 2, 3]);
        var other = Directory.CreateDirectory(Path.Combine(Root, "another-customer", "open")).FullName;
        await PutAsync(other, "p.csv", [4, 5, 6]);
        await using var opened = new SharedFolders(new FileExchangeOptions(Root), new Customer(Rig.Code)).Open("open");
        var entry = Assert.Single(await opened.ListAsync(Ct));

        Directory.Move(mine, mine + "-away");
        Directory.CreateSymbolicLink(mine, other);
        foreach (var act in new Func<Task>[]
                 {
                     () => opened.ListAsync(Ct), () => opened.ReadAsync(entry, 1000, Ct), () => opened.RenameAsync("p.csv", "q.csv", Ct), () => opened.ArchiveAsync(entry, "a.csv", Ct), () => opened.PrepareArchiveAsync(Ct),
                     () => opened.DeliverAsync("d.csv", [7], Ct),
                 })
        {
            Assert.Equal("errors.file_exchange.folder_invalid", (await Assert.ThrowsAsync<FileExchangeFaultException>(act)).ErrorKey);
        }

        Assert.Equal(["p.csv"], Names(other));
        Assert.Empty(Directory.GetDirectories(other));
        Directory.Delete(mine);
    }

    [Fact]
    public async Task FR_KRN_INT_06_L2_a_named_pipe_is_refused_without_being_opened()
    {
        var folder = Folder("pipe");
        using (var made = Process.Start("mkfifo", Path.Combine(folder, "x.csv")))
        {
            await made.WaitForExitAsync(Ct);
        }

        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "pipe"));
        await RunAsync(exchange, ticks: 1).WaitAsync(TimeSpan.FromSeconds(60), Ct); // opening it would wait for ever
        Assert.Equal(("failed", "errors.import.empty_file"), End(Assert.Single(await RunsAsync(exchange))));
        Assert.Empty(Names(folder));
    }

    // ------------------------------------------------------------------ M2

    [Fact]
    public async Task FR_KRN_INT_06_M2_a_file_that_cannot_be_archived_stops_no_other_is_imported_once_and_pauses_the_exchange_after_three_runs()
    {
        var folder = Folder("stuck");
        Worker(s => s.Replace(ServiceDescriptor.Singleton<ISftpTransport>(new LocalSftp(Root, Rig.Code) { NotArchived = "one.csv" })));
        var server = await Setup.SetAsync(Rig.Code, "local", "Local", "files.test", 22, "erp", "SHA256:" + new string('A', 43), "password", "not-used", _fx.Admin.Email, Ct);
        await PutAsync(folder, "one.csv", ImportRig.UsersCsv("frj", 1));
        await PutAsync(folder, "two.csv", ImportRig.UsersCsv("frk", 1));
        var owner = await ImporterAsync();
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "stuck", connector: server), owner);
        await RunAsync(exchange);
        Assert.Equal((1L, 1L), (await UsersAsync("frj"), await UsersAsync("frk")));
        Assert.EndsWith("-two.csv", Assert.Single(Archived(folder)), StringComparison.Ordinal);
        Assert.Equal((1, "active"), await ExchangeAsync(exchange));

        await RunAsync(exchange);
        await RunAsync(exchange);
        Assert.Equal((3, "paused"), await ExchangeAsync(exchange));
        var runs = await RunsAsync(exchange);
        Assert.Equal(3, runs.Count(r => End(r) == ("failed", "errors.file_exchange.not_moved")));
        Assert.Equal(2, runs.Count(r => Text(r, "status") == "done"));
        Assert.Equal(5, runs.Count);
        Assert.Equal(1, await UsersAsync("frj"));
        Assert.Equal(1, await NoticesAsync(Attention, owner));
    }

    [Fact]
    public async Task FR_KRN_INT_06_M2_a_folder_whose_archive_cannot_be_made_imports_nothing()
    {
        var folder = Folder("noarchive");
        await File.WriteAllTextAsync(Path.Combine(folder, "archive"), "a file, not a folder", Ct);
        await PutAsync(folder, "n.csv", ImportRig.UsersCsv("frl", 1));
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "noarchive"));
        await RunAsync(exchange);
        Assert.Equal(("failed", "errors.file_exchange.refused"), End(Assert.Single(await RunsAsync(exchange))));
        Assert.Equal(["archive", "n.csv"], Names(folder));
        Assert.Equal(0, await UsersAsync("frl"));
    }

    // ------------------------------------------------------------------ M3

    [Theory]
    [InlineData("right", "errors.file_exchange.owner_forbidden")]
    [InlineData("left", "errors.file_exchange.owner_inactive")]
    [InlineData("ended", "errors.file_exchange.owner_inactive")] // the last day of the account is over, before any job disabled it (S1.94b, R-3110)
    public async Task FR_KRN_INT_06_M3_an_owner_who_can_no_longer_act_is_a_failure_of_the_exchange_and_the_people_who_can_are_told(string how, string error)
    {
        var owner = await ImporterAsync();
        var colleague = await PersonAsync(null, "itg.file_exchanges.manage");
        var elsewhere = await PersonAsync(Company, "itg.file_exchanges.manage"); // one company only: could not open it
        var folder = Folder("owner" + how);
        await PutAsync(folder, "o.csv", ImportRig.UsersCsv("frm", 1));
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "owner" + how), owner);
        if (how == "ended")
        {
            await Rig.ExecAsync("update iam.users set access_valid_to = ($2::timestamptz at time zone 'Asia/Karachi')::date - 1, updated_at = now(), row_version = row_version + 1 where id = $1", Ct, owner, Rig.Docs.Clock.UtcNow);
        }
        else if (how == "left")
        {
            await Rig.ExecAsync("update iam.users set status = 'disabled', updated_at = now(), row_version = row_version + 1 where id = $1", Ct, owner);
        }
        else
        {
            await LoseAsync(owner, "itg.file_exchanges.manage");
        }

        for (var i = 0; i < 3; i++)
        {
            await RunAsync(exchange, ticks: 1);
        }

        Assert.All(await RunsAsync(exchange), r => Assert.Equal(("failed", error), End(r)));
        Assert.Equal((3, "paused"), await ExchangeAsync(exchange));
        Assert.Equal(["o.csv"], Names(folder));
        Assert.Equal((1L, 0L, 0L), (await NoticesAsync(Attention, colleague), await NoticesAsync(Attention, owner), await NoticesAsync(Attention, elsewhere)));
    }

    // ------------------------------------------------------------------ M4

    [Fact]
    public async Task FR_KRN_INT_06_M4_a_pause_by_a_person_stops_the_file_that_is_under_way()
    {
        var folder = Folder("halt");
        var outbound = await CreateAsync(Outbound("halt"));
        await RunAsync(outbound, ticks: 1);
        Assert.Equal("exporting", Text(Assert.Single(await RunsAsync(outbound)), "status"));
        Assert.Equal(HttpStatusCode.OK, (await Rig.PostJsonAsync($"{Base}/{outbound}/pause", null, Ct)).Status);
        await TickAsync();
        await TickAsync();
        Assert.Empty(Names(folder));
        Assert.Equal(("failed", "errors.file_exchange.paused_by_person"), End(Assert.Single(await RunsAsync(outbound))));
        Assert.Equal((0, "paused"), await ExchangeAsync(outbound)); // no failure of the exchange

        await PutAsync(folder, "h.csv", ImportRig.UsersCsv("frn", 1));
        var inbound = await CreateAsync(await InboundAsync(autoCommit: true, folder: "halt"));
        await RunAsync(inbound, ticks: 1);
        Assert.Equal("checking", Text(Assert.Single(await RunsAsync(inbound)), "status"));
        Assert.Equal(HttpStatusCode.OK, (await Rig.PostJsonAsync($"{Base}/{inbound}/pause", null, Ct)).Status);
        await TickAsync();
        await TickAsync();
        Assert.Equal("attention", Text(Assert.Single(await RunsAsync(inbound)), "status"));
        Assert.Equal(0, await UsersAsync("frn"));
    }

    [Fact]
    public async Task FR_KRN_INT_06_M4_a_pause_reaches_a_delivery_that_has_started_and_the_files_still_waiting()
    {
        var folder = Folder("late");
        var sftp = new LocalSftp(Root, Rig.Code);
        Worker(s => s.Replace(ServiceDescriptor.Singleton<ISftpTransport>(sftp)));
        var server = await Setup.SetAsync(Rig.Code, "local", "Local", "files.test", 22, "erp", "SHA256:" + new string('A', 43), "password", "not-used", _fx.Admin.Email, Ct);
        var outbound = await CreateAsync(Outbound("late", connector: server));
        await RunAsync(outbound, ticks: 1);
        sftp.Opening = () => Rig.PostJsonAsync($"{Base}/{outbound}/pause", null, Ct);
        await TickAsync();
        Assert.Empty(Names(folder));
        Assert.Equal(("failed", "errors.file_exchange.paused_by_person"), End(Assert.Single(await RunsAsync(outbound))));

        sftp.Opening = null;
        await PutAsync(folder, "k1.csv", ImportRig.UsersCsv("fro", 1));
        await PutAsync(folder, "k2.csv", ImportRig.UsersCsv("frp", 1));
        var inbound = await CreateAsync(await InboundAsync(autoCommit: false, folder: "late", connector: server));
        sftp.Archived = () => Rig.PostJsonAsync($"{Base}/{inbound}/pause", null, Ct);
        await RunAsync(inbound, ticks: 1);
        Assert.Single(await RunsAsync(inbound));
        Assert.Single(Names(folder));
    }

    // ------------------------------------------------------------------ M5, M6

    [Fact]
    public async Task FR_KRN_INT_06_M5_a_kept_copy_asks_for_the_right_it_was_made_with_whatever_the_exchange_is_now()
    {
        var owner = await PersonAsync(null, "itg.file_exchanges.manage", "itg.imports.manage", "iam.users.create", "iam.users.read", "iam.users.update", "itg.exports.run", "org.branches.read");
        await PutAsync(Folder("kept"), "m.csv", ImportRig.UsersCsv("frq", 1));
        var name = "Kept " + Guid.NewGuid().ToString("N")[..6];
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "kept", name: name), owner);
        await RunAsync(exchange, by: owner);
        var imported = $"{Base}/{exchange}/runs/{Text(Assert.Single(await RunsAsync(exchange, owner)), "id")}/file";
        Assert.Equal(HttpStatusCode.OK, (await Rig.GetAsync(imported, Ct, owner)).Status);

        await LoseAsync(owner, "itg.imports.manage");
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.GetAsync(imported, Ct, owner));
        var version = (await Rig.GetAsync($"{Base}/{exchange}", Ct, owner)).Json.GetProperty("rowVersion").GetInt64();
        var changed = await Rig.PutJsonAsync($"{Base}/{exchange}", Outbound("kept", name: name, rowVersion: version), Ct, owner);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Text);
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.GetAsync(imported, Ct, owner));

        // A list that was sent asks for the right to that list.
        await RunAsync(exchange, by: owner);
        var sent = (await RunsAsync(exchange, owner)).First(r => Text(r, "exportId") is not null);
        var file = $"{Base}/{exchange}/runs/{Text(sent, "id")}/file";
        Assert.Equal(HttpStatusCode.OK, (await Rig.GetAsync(file, Ct, owner)).Status);
        await LoseAsync(owner, "org.branches.read");
        await ExpectAsync(HttpStatusCode.Forbidden, "errors.access.forbidden", Rig.GetAsync(file, Ct, owner));
    }

    [Fact]
    public async Task FR_KRN_INT_06_M6_what_an_exchange_sends_is_in_the_change_log()
    {
        var name = "Logged " + Guid.NewGuid().ToString("N")[..6];
        var exchange = await CreateAsync(Outbound(columns: ["code"], name: name));
        async Task<JsonElement?> LoggedAsync(string action)
        {
            using var changes = JsonDocument.Parse(await Rig.ScalarAsync<string>("select changes::text from aud.change_log where entity_type = 'itg.file_exchanges' and entity_id = $1 and action = $2 order by occurred_at desc, id desc limit 1", Ct, exchange, action));
            var entry = changes.RootElement.EnumerateArray().Where(f => f.GetProperty("field").GetString() == "definition").Select(f => f.Clone()).ToList();
            return entry.Count == 0 ? null : entry[0];
        }

        Assert.Equal(["code"], (await LoggedAsync("create"))!.Value.GetProperty("after").GetProperty("columns").EnumerateArray().Select(x => x.GetString()));
        async Task ChangeAsync(params string[] columns)
        {
            Rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
            var version = (await Rig.GetAsync($"{Base}/{exchange}", Ct)).Json.GetProperty("rowVersion").GetInt64();
            var changed = await Rig.PutJsonAsync($"{Base}/{exchange}", Outbound(columns: columns, name: name, rowVersion: version), Ct);
            Assert.True(changed.Status == HttpStatusCode.OK, changed.Text);
        }

        await ChangeAsync("code", "nameI18n");
        var widened = (await LoggedAsync("update"))!.Value;
        Assert.Equal((1, 2), (widened.GetProperty("before").GetProperty("columns").GetArrayLength(), widened.GetProperty("after").GetProperty("columns").GetArrayLength()));
        await ChangeAsync("code", "nameI18n");
        Assert.Null(await LoggedAsync("update")); // unchanged is not a change, however the database orders the fields
    }

    // ------------------------------------------------------------------ L3, L5, L6, L9, L10

    [Fact]
    public async Task FR_KRN_INT_06_L3_a_server_the_operator_changes_between_the_two_readings_is_not_used()
    {
        Task<Guid> SetAsync(string host, string password) => Setup.SetAsync(Rig.Code, "moving", "Moving", host, 22, "erp", "SHA256:" + new string('B', 43), "password", password, _fx.Admin.Email, Ct);
        var id = await SetAsync("old.test", "old-password");
        await using var c = await Rig.Jobs.OwnerAsync(null, Ct);
        var secrets = new HookedSecrets(_fx.Secrets);
        Assert.Equal(("old.test", "old-password"), (await new SftpServers(secrets).ResolveAsync(c, Rig.Code, id, Ct)) is { } s ? (s.Host, s.Credential) : default);
        secrets.Before = () => SetAsync("new.test", "new-password");
        Assert.Null(await new SftpServers(secrets).ResolveAsync(c, Rig.Code, id, Ct)); // never the new password with the old address
    }

    [Fact]
    public async Task FR_KRN_INT_06_L5_the_same_file_after_its_import_was_undone_is_not_taken_and_its_owner_is_told()
    {
        var folder = Folder("undone");
        var content = ImportRig.UsersCsv("frs", 1);
        await PutAsync(folder, "u.csv", content);
        var exchange = await CreateAsync(await InboundAsync(autoCommit: true, folder: "undone"));
        await RunAsync(exchange);
        var told = await NoticesAsync(NotImported, Rig.Admin);
        var batch = Guid.Parse(Text(Assert.Single(await RunsAsync(exchange)), "importBatchId")!);
        await PutAsync(folder, "u-again.csv", content);
        await RunAsync(exchange);
        Assert.Equal(("duplicate", null), End((await RunsAsync(exchange))[0]));
        Assert.Equal(told, await NoticesAsync(NotImported, Rig.Admin)); // an ordinary repetition is no news

        await Rig.ExecAsync("update itg.import_batches set status = 'rolled_back', rolled_back_at = now() where id = $1", Ct, batch);
        await PutAsync(folder, "u-once-more.csv", content);
        await RunAsync(exchange);
        Assert.Equal(("duplicate", "errors.file_exchange.taken_before"), End((await RunsAsync(exchange))[0]));
        Assert.Equal(told + 1, await NoticesAsync(NotImported, Rig.Admin));
        Assert.Equal((0, "active"), await ExchangeAsync(exchange));
    }

    [Fact]
    public async Task FR_KRN_INT_06_L6_an_import_belongs_to_the_company_of_the_exchange()
    {
        var (companyB, _, _, _) = await Rig.UnitSetupAsync(Ct);
        await PutAsync(Folder("company"), "c.csv", ImportRig.UsersCsv("frt", 1));
        var body = JsonSerializer.SerializeToNode(await InboundAsync(autoCommit: true, folder: "company"))!;
        body["companyId"] = companyB;
        var exchange = await CreateAsync(body);
        await RunAsync(exchange);
        Assert.Equal(companyB, await Rig.ScalarAsync<Guid>("select company_id from itg.import_batches where id = $1", Ct, Guid.Parse(Text(Assert.Single(await RunsAsync(exchange)), "importBatchId")!)));
    }

    [Fact]
    public async Task FR_KRN_INT_06_L9_a_start_that_finds_another_one_running_comes_again()
    {
        var folder = Folder("busy");
        await PutAsync(folder, "b1.csv", ImportRig.UsersCsv("fru", 1));
        var body = JsonSerializer.SerializeToNode(await InboundAsync(autoCommit: true, folder: "busy"))!;
        body["frequency"] = "monthly";
        body["monthDay"] = 1;
        var exchange = await CreateAsync(body);
        await using (var other = await Rig.Jobs.OwnerAsync(null, Ct))
        {
            await TenancyFixture.ExecAsync(other, "select pg_advisory_lock(hashtextextended($1, 0))", Ct, "file_exchange:" + exchange.ToString("N"));
            await RunAsync(exchange, ticks: 2);
            Assert.Empty(await RunsAsync(exchange));
            await TenancyFixture.ExecAsync(other, "select pg_advisory_unlock(hashtextextended($1, 0))", Ct, "file_exchange:" + exchange.ToString("N"));
        }

        for (var i = 0; i < 3; i++)
        {
            await TickAsync(); // nobody asks again; the next month's run is weeks away
        }

        Assert.Equal("done", Text(Assert.Single(await RunsAsync(exchange)), "status"));
        Assert.Equal(1, await UsersAsync("fru"));
    }

    [Fact]
    public async Task FR_ADM_INT_03_L10_a_mail_check_that_breaks_off_gives_its_trial_back()
    {
        var mail = new MailSetup(_fx.Options, _fx.Secrets, Rig.Docs.Clock, _fx.Migrations);
        await mail.SetServerAsync(Rig.Code, "mail.test", 25, "none", null, "it@acme.test", "not-to-be-shown", _fx.Admin.Email, Ct);
        try
        {
            var check = new HookedMailCheck();
            Worker(s => s.Replace(ServiceDescriptor.Singleton<IMailServerCheck>(check)));
            async Task<string?> CheckAsync()
            {
                const string Catalogue = "/api/itg/connector-catalogue";
                Rig.Docs.Clock.Advance(TimeSpan.FromSeconds(1));
                var instance = (await Rig.GetAsync(Catalogue, Ct)).Json.EnumerateArray().SelectMany(g => g.GetProperty("connectors").EnumerateArray()).Single(c => Text(c, "code") == "email").GetProperty("instances")[0];
                var query = "?connectorId=" + Text(instance, "id");
                Assert.Equal(HttpStatusCode.Accepted, (await Rig.PostJsonAsync($"{Catalogue}/email/check{query}", null, Ct)).Status);
                await Rig.RunJobsAsync(Ct);
                return Text((await Rig.GetAsync($"{Catalogue}/email/events{query}", Ct)).Json.EnumerateArray().First(), "outcome");
            }

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal("failed", await CheckAsync());
            }

            Assert.Equal("paused", await CheckAsync());
            Rig.Docs.Clock.Advance(TimeSpan.FromMinutes(2)); // the pause is over: one trial
            check.Answer = () => throw new InvalidOperationException("broke off");
            await CheckAsync();
            check.Answer = () => true;
            Assert.Equal("ok", await CheckAsync());
        }
        finally
        {
            await mail.ClearAsync(Rig.Code, _fx.Admin.Email, Ct);
        }
    }

    // ------------------------------------------------------------------ the re-check: N1, N2, N3, N5

    [Fact]
    public async Task FR_KRN_INT_06_N1_a_person_can_also_stop_an_exchange_that_paused_itself()
    {
        var folder = Folder("itself");
        var exchange = await CreateAsync(Outbound("itself"));
        await RunAsync(exchange, ticks: 1);
        await Rig.ExecAsync("update itg.file_exchanges set status = 'paused', paused_reason = 'errors.file_exchange.too_many_failures', consecutive_failures = 3 where id = $1", Ct, exchange);
        var paused = await Rig.PostJsonAsync($"{Base}/{exchange}/pause", null, Ct);
        Assert.True(paused.Status == HttpStatusCode.OK, paused.Text);
        Assert.Equal("errors.file_exchange.paused_by_person", Text(paused.Json, "pausedReason"));
        await TickAsync();
        await TickAsync();
        Assert.Empty(Names(folder));
        Assert.Equal(("failed", "errors.file_exchange.paused_by_person"), End(Assert.Single(await RunsAsync(exchange))));
        await ExpectAsync(HttpStatusCode.Conflict, "errors.file_exchange.not_active", Rig.PostJsonAsync($"{Base}/{exchange}/pause", null, Ct)); // stopped already
        Assert.Contains("paused_reason", await Rig.ScalarAsync<string>("select changes::text from aud.change_log where entity_id = $1 order by occurred_at desc, id desc limit 1", Ct, exchange), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_INT_06_N2_N5_the_run_names_its_kept_copy_so_it_can_be_held_and_a_slow_store_holds_nobody_up()
    {
        var (held, plain) = (await TakeAsync("frv"), await TakeAsync("frw"));
        var holder = await PersonAsync(null, "doc.files.legal_hold");
        var hold = await Rig.PutJsonAsync($"/api/doc/attachments/{Text(held, "archiveFileId")}/legal-hold", new { hold = true, reason = "a dispute" }, Ct, holder);
        Assert.True(hold.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, hold.Text);
        var exchange = await CreateAsync(Outbound());
        var others = 0;
        Worker(s => s.Replace(ServiceDescriptor.Singleton<IFileStore>(new HookedStore(new LocalFolderFileStore(Rig.Docs.Root))
        {
            // While the content is being removed somebody changes something else: the change log is free for them.
            Deleting = async key =>
            {
                Assert.Equal(HttpStatusCode.OK, (await Rig.PostJsonAsync($"{Base}/{exchange}/{(others++ % 2 == 0 ? "pause" : "resume")}", null, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).Status);
            },
        })));
        Rig.Docs.Clock.Advance(TimeSpan.FromDays(91));
        await PurgeAsync();
        Assert.True(others > 0);
        var after = Assert.Single(await RunsAsync(ExchangeOf(plain)));
        Assert.Equal((false, JsonValueKind.Null), (after.GetProperty("archived").GetBoolean(), after.GetProperty("archiveFileId").ValueKind));
        Assert.True(Assert.Single(await RunsAsync(ExchangeOf(held))).GetProperty("archived").GetBoolean());
    }

    [Fact]
    public async Task FR_KRN_INT_06_N3_an_export_that_cannot_be_deleted_does_not_keep_the_archive_copies()
    {
        var copy = await TakeAsync("fry");
        var asked = await Rig.PostJsonAsync("/api/itg/exports", new { source = "org.branches", format = "csv", columns = new[] { new { field = "code" } }, companyId = Company, language = "en" }, Ct);
        Assert.True(asked.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, asked.Text);
        var export = asked.Json.GetProperty("id").GetGuid();
        await Rig.RunJobsAsync(Ct);
        var stuck = await Rig.ScalarAsync<string>("select f.storage_key from itg.export_jobs x join doc.files f on f.id = x.file_id where x.id = $1", Ct, export);
        Worker(s => s.Replace(ServiceDescriptor.Singleton<IFileStore>(new HookedStore(new LocalFolderFileStore(Rig.Docs.Root)) { Deleting = key => key == stuck ? throw new IOException("the store does not answer") : Task.CompletedTask })));
        Rig.Docs.Clock.Advance(TimeSpan.FromDays(91));
        await PurgeAsync();
        Assert.False(Assert.Single(await RunsAsync(ExchangeOf(copy))).GetProperty("archived").GetBoolean());
        Assert.NotEqual("succeeded", await Rig.ScalarAsync<string>("select r.status from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'kernel.export_expire' order by r.created_at desc, r.id desc limit 1", Ct)); // seen, not hidden
    }

    private sealed class HookedStore(IFileStore inner) : IFileStore
    {
        public Func<string, Task> Deleting { get; init; } = _ => Task.CompletedTask;

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken) => inner.PutAsync(key, content, cancellationToken);

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => inner.GetAsync(key, cancellationToken);

        public async Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            await Deleting(key);
            await inner.DeleteAsync(key, cancellationToken);
        }

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => inner.ExistsAsync(key, cancellationToken);
    }

    // ------------------------------------------------------------------ doubles

    private sealed class HookedScanner : IVirusScanner
    {
        public bool Down { get; set; }

        public Action? Meanwhile { get; init; }

        public Task<(ScanVerdict Verdict, string? Detail)> ScanAsync(byte[] content, CancellationToken cancellationToken)
        {
            Meanwhile?.Invoke();
            return Task.FromResult<(ScanVerdict, string?)>(Down ? (ScanVerdict.Unavailable, "down") : (ScanVerdict.Clean, null));
        }
    }

    private sealed class HookedMailCheck : IMailServerCheck
    {
        public Func<bool> Answer { get; set; } = () => false;

        public Task<bool> ReachableAsync(MailServer server, CancellationToken cancellationToken) => Task.FromResult(Answer());
    }

    private sealed class HookedSecrets(ISecretStore inner) : ISecretStore
    {
        public Func<Task>? Before { get; set; }

        public async Task<string?> GetAsync(string reference, CancellationToken cancellationToken)
        {
            await (Before?.Invoke() ?? Task.CompletedTask);
            return await inner.GetAsync(reference, cancellationToken);
        }

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken) => inner.PutAsync(reference, value, cancellationToken);
    }

    private sealed class Customer(string code) : ITenantContext
    {
        public bool IsResolved => true;

        public string TenantCode => code;

        public TenantAccessMode AccessMode => TenantAccessMode.Full;

        public IReadOnlySet<string> InstalledModules { get; } = new HashSet<string>();

        public string EnvironmentType => "production";
    }

    /// <summary>An SFTP server that is a folder beside the test, so a test can stop in the middle and refuse one move.</summary>
    private sealed class LocalSftp(string root, string customer) : ISftpTransport
    {
        public string? NotArchived { get; init; }

        public Func<Task>? Opening { get; set; }

        public Func<Task>? Archived { get; set; }

        public async Task<IExchangeFolder> OpenAsync(SftpServer server, string folder, CancellationToken cancellationToken)
        {
            await (Opening?.Invoke() ?? Task.CompletedTask);
            return new Opened(this, new SharedFolders(new FileExchangeOptions(root), new Customer(customer)).Open(folder));
        }

        private sealed class Opened(LocalSftp server, IExchangeFolder inner) : IExchangeFolder
        {
            public ValueTask DisposeAsync() => inner.DisposeAsync();

            public Task<IReadOnlyList<ExchangeEntry>> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);

            public Task PrepareArchiveAsync(CancellationToken cancellationToken) => inner.PrepareArchiveAsync(cancellationToken);

            public Task<ExchangeEntry> RenameAsync(string name, string newName, CancellationToken cancellationToken) => inner.RenameAsync(name, newName, cancellationToken);

            public Task<byte[]> ReadAsync(ExchangeEntry entry, long maxBytes, CancellationToken cancellationToken) => inner.ReadAsync(entry, maxBytes, cancellationToken);

            public async Task ArchiveAsync(ExchangeEntry entry, string archiveName, CancellationToken cancellationToken)
            {
                if (server.NotArchived is { } name && archiveName.EndsWith(name, StringComparison.Ordinal))
                {
                    throw new FileExchangeFaultException(FileExchangeFaultException.Refused);
                }

                await inner.ArchiveAsync(entry, archiveName, cancellationToken);
                await (server.Archived?.Invoke() ?? Task.CompletedTask);
            }

            public Task DeliverAsync(string name, byte[] content, CancellationToken cancellationToken) => inner.DeliverAsync(name, content, cancellationToken);
        }
    }
}
