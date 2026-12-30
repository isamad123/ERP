using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Offboarding;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.Offboarding;

/// <summary>
/// A customer who leaves (slice G19; FR-ADM-PLT-11, FR-KRN-TEN-10, R-3372 to R-3379): closed and deleted by two people each, never before the waiting time, the copy, the holds and the legal hold allow it; the deletion
/// takes everything of this customer and nothing of a neighbour whose code begins alike, goes on after a stop, and ends with a signed certificate. The host runs with the two narrow logins of an installation (G31).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class OffboardingTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int KeepDays = 45;
    private readonly string _work = Directory.CreateTempSubdirectory("erp-g19-").FullName;
    private readonly List<string> _made = [];
    private readonly byte[] _key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    private Func<string, CancellationToken, Task>? _before;
    private PlatformHarness h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Exchange => Path.Combine(_work, "exchange");

    private LocalFolderFileStore Files => new(Path.Combine(_work, "files"));

    private string Backups => Path.Combine(h.WebRoot!, "backups");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Exchange);
        Directory.CreateDirectory(Path.Combine(_work, "files"));
        h = await StartAsync(KeepDays.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(Backups);
        await MarkAsync();
        // Servers other tests registered with an address nobody answers: a retired one that cannot be reached is named on the certificate, any other stops the deletion (tested below).
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set status = 'retired' where port <> (select port from cp.db_clusters where name = $1)", Ct, fx.ClusterName);
    }

    /// <summary>What <c>migrate</c> does at an installation: its mark in the places that keep customers' data outside the databases (R-3721).</summary>
    private async Task MarkAsync()
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var id = await InstallationMark.IdAsync(cp, Ct);
        foreach (var store in new IFileStore[] { Files, InstallationMark.Folder(Backups), InstallationMark.Folder(Exchange) })
        {
            await InstallationMark.EnsureAsync(store, _ => Task.FromResult(false), id, h.Clock.UtcNow, takeOver: false, Ct);
        }
    }

    private Task<PlatformHarness> StartAsync(string? keepDays, bool exchangeKnown = true) => PlatformHarness.StartOperationsAsync(fx, Ct, extra: s =>
    {
        s.RemoveAll<IFileStore>();
        s.AddSingleton<IFileStore>(Files);
        s.AddSingleton(new DeletionStepHook((step, ct) => _before?.Invoke(step, ct) ?? Task.CompletedTask));
    }, more: new Dictionary<string, string?> { ["Platform:Offboarding:LegalKeepDays"] = keepDays, ["FileExchange:Root"] = exchangeKnown ? Exchange : null, ["ERP_BACKUP_KEY"] = Convert.ToBase64String(_key) });

    public async ValueTask DisposeAsync()
    {
        await h.DisposeAsync();
        // What a test left of the databases it made by hand: their owner logins go with the fixture.
        await using (var server = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await server.OpenAsync(CancellationToken.None);
            foreach (var database in _made)
            {
                await TenancyFixture.ExecAsync(server, $"drop database if exists \"{database}\" with (force)", CancellationToken.None);
            }

            foreach (var login in _made.Where(d => d.StartsWith("erp_e_", StringComparison.Ordinal)))
            {
                await TenancyFixture.ExecAsync(server, $"drop role if exists \"{login}_owner\"", CancellationToken.None);
            }
        }

        Directory.Delete(_work, recursive: true);
    }

    private sealed record People(PlatformPerson Provisioning, PlatformPerson Admin);

    private async Task<People> PeopleAsync() => new(await h.PersonAsync(PlatformRoles.Provisioning, Ct), await h.PersonAsync(PlatformRoles.PlatformAdmin, Ct));

    private static string Of(string code, string rest = "") => $"/api/platform/customers/{code}/offboarding{rest}";

    /// <summary>A customer with something in every place the product keeps data: files, an exchange folder, a device's password, a backup, a database left behind by a rollback, a test copy.</summary>
    private async Task<string> CustomerAsync(string? code = null)
    {
        code ??= "lv" + Guid.NewGuid().ToString("N")[..8];
        await fx.ProvisionAsync(code, Ct);
        await FillAsync(code);
        return code;
    }

    private async Task FillAsync(string code)
    {
        foreach (var key in new[] { $"tenants/{code}/files/a", $"tenants/{code}/files/b", $"tenants/{code}/uploads/x/0", $"tenants/{code}-uat/files/c" })
        {
            await Files.PutAsync(key, Encoding.UTF8.GetBytes(key), Ct);
        }

        Directory.CreateDirectory(Path.Combine(Exchange, code, "in"));
        await File.WriteAllTextAsync(Path.Combine(Exchange, code, "in", "rows.csv"), "a,b", Ct);
        await fx.Secrets.PutAsync($"hrm.device.{code}.{Guid.NewGuid():N}", "device password", Ct);
        await fx.Secrets.PutAsync($"tenants/{code}/webhooks/{Guid.NewGuid():N}", "secret", Ct);
        await fx.Secrets.PutAsync($"tenants/{code}-uat/field-key-v1", "key of the copy", Ct);
        await fx.Secrets.PutAsync($"tenant/{code}-uat/owner", "login of the copy", Ct);
        await using var server = new NpgsqlConnection(fx.AdminConnectionString);
        await server.OpenAsync(Ct);
        await TenancyFixture.ExecAsync(server, $"create role \"erp_e_{code}_uat_owner\" login", Ct);
        await TenancyFixture.ExecAsync(server, $"create database \"erp_e_{code}_uat\" owner \"erp_e_{code}_uat_owner\"", Ct);
        await TenancyFixture.ExecAsync(server, $"create database \"erp_rb_{code}_20310101000000\" owner \"erp_t_{code}_owner\"", Ct);
        await TenancyFixture.ExecAsync(server, $"create database \"drill_{code}\" owner \"erp_t_{code}_owner\"", Ct); // an operator's restore drill nobody dropped
        _made.AddRange([$"erp_e_{code}_uat", $"erp_rb_{code}_20310101000000", $"drill_{code}"]);
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.tenant_databases (id, tenant_id, db_cluster_id, env_type, database_name, app_secret_ref, status, masked_at, outbound_allowlist, masking_report, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), d.tenant_id, d.db_cluster_id, 'uat', 'erp_e_' || t.code || '_uat', 'tenant/' || t.code || '-uat', 'ready', now(), '["tester@example.test"]', '{"tables":1}', now(), d.created_by, now(), d.updated_by
            from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'
            """, Ct, code);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.tenant_domains (id, tenant_id, host, is_primary, tenant_database_id, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), tenant_id, database_name || '.example.test', false, id, now(), created_by, now(), updated_by from cp.tenant_databases where database_name = 'erp_e_' || $1 || '_uat'
            """, Ct, code);
    }

    private async Task<string> TextAsync(string sql, params object[] values)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        return await TenancyFixture.ScalarTextAsync(cp, sql, Ct, values) ?? string.Empty;
    }

    private async Task<Guid> OpenRequestAsync(string code, string kind) =>
        Guid.Parse(await TextAsync("select r.id::text from cp.platform_requests r join cp.tenants t on t.id = r.tenant_id where t.code = $1 and r.kind = $2 order by (r.status = 'pending') desc, r.requested_at desc limit 1", code, kind));

    private async Task<Answer> ApproveAsync(string code, string kind, PlatformPerson by) => await h.PostConsoleAsync($"/api/platform/requests/{await OpenRequestAsync(code, kind)}/approve", new { note = "ok" }, by.AccessToken, Ct);

    private static object CloseBody(object? agreed = null, string? certificate = null) => new { reason = "Contract ended", contactName = "Amina Shah", contactEmail = "amina@customer.test", agreedUntil = agreed, earlierCertificate = certificate };

    private async Task CloseAsync(string code, People p, object? agreed = null, string? certificate = null)
    {
        var asked = await h.PostConsoleAsync(Of(code, "/close-request"), CloseBody(agreed, certificate), p.Provisioning.AccessToken, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var approved = await ApproveAsync(code, PlatformRequestKinds.TenantClose, p.Admin);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("offboarding", await TextAsync("select status from cp.tenants where code = $1", code));
    }

    /// <summary>The clock moves on; the people sign in again (a console session ends after minutes).</summary>
    private async Task DaysAsync(double days, People p)
    {
        h.Clock.Advance(TimeSpan.FromDays(days));
        await h.SignInAsync(p.Provisioning, Ct);
        await h.SignInAsync(p.Admin, Ct);
    }

    private const string Declined = "Amina Shah wrote on 3 July by letter that no copy is wanted.";

    private async Task CopyAndCountAsync(string code, People p)
    {
        var said = await h.PostConsoleAsync(Of(code, "/copy-statement"), new { state = "declined", statement = Declined }, p.Provisioning.AccessToken, Ct);
        Assert.True(said.Status == HttpStatusCode.OK, said.Body);
        await CountAsync(code, p);
    }

    private async Task CountAsync(string code, People p)
    {
        var counted = await h.PostConsoleAsync($"/api/platform/capacity/refresh?customer={code}", null, p.Provisioning.AccessToken, Ct);
        Assert.True(counted.Status == HttpStatusCode.OK && counted.Body.Contains("\"ok\":true", StringComparison.Ordinal), counted.Body);
    }

    private object DeleteBody(int held = 0, bool settled = true) => new { reason = "Waiting time is over", filesHeld = held, holdsSettled = settled, outsideCopiesUntil = DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime).AddDays(400), outsideCopiesNote = "Daily backup of the whole machine" };

    private async Task<string> ReadyAsync(People p, string? code = null)
    {
        code = await CustomerAsync(code);
        await CloseAsync(code, p);
        await CopyAndCountAsync(code, p);
        await DaysAsync(KeepDays + 1, p);
        return code;
    }

    private async Task ApprovedDeletionAsync(string code, People p, int held = 0)
    {
        var asked = await h.PostConsoleAsync(Of(code, "/delete-request"), DeleteBody(held), p.Provisioning.AccessToken, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var approved = await ApproveAsync(code, PlatformRequestKinds.TenantDelete, p.Admin);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    /// <summary>The answer the console page is tested with. The servers that could not be looked at depend on what other tests registered, so one name stands for them.</summary>
    private async Task SameAsync(string name, string path, People p, params string[] words)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse((await h.GetConsoleAsync(path, p.Admin.AccessToken, Ct)).Body)!;
        if (node is System.Text.Json.Nodes.JsonObject one && one["certificate"] is { } certificate)
        {
            certificate["servers_not_seen"] = new System.Text.Json.Nodes.JsonArray("pk-old");
        }

        Web.WebAnswers.Same(name, JsonSerializer.SerializeToElement(node), words);
    }

    private Task<Answer> StartDeletionAsync(string code, People p) => h.PostConsoleAsync(Of(code, "/delete"), new { code }, p.Admin.AccessToken, Ct);

    private async Task<JsonElement> EndedAsync(string code, People p)
    {
        while (true)
        {
            var view = await h.GetConsoleAsync(Of(code), p.Admin.AccessToken, Ct);
            Assert.True(view.Status == HttpStatusCode.OK, view.Body);
            if (!view.Json.GetProperty("running").GetBoolean())
            {
                return view.Json;
            }

            await Task.Delay(100, Ct);
        }
    }

    private async Task<JsonElement> DeleteAsync(string code, People p)
    {
        var started = await StartDeletionAsync(code, p);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        return await EndedAsync(code, p);
    }

    /// <summary>Everything the product keeps about a code, looked for by the test itself: databases, logins, files, exchange folder, secrets, backups, served addresses.</summary>
    private async Task<List<string>> TracesAsync(string code)
    {
        var found = new List<string>();
        await using (var server = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await server.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("select 'database ' || datname from pg_database where datname ~ $1 union all select 'login ' || rolname from pg_roles where rolname ~ $1", server);
            command.Parameters.Add(new NpgsqlParameter { Value = $"(^|_){code}(_|$)" });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                found.Add(reader.GetString(0));
            }
        }

        foreach (var folder in new[] { code, code + "-uat", code + "-sandbox" })
        {
            found.AddRange(new[] { Path.Combine(_work, "files", "tenants", folder), Path.Combine(Exchange, folder) }.Where(Directory.Exists));
            foreach (var kept in new[] { $"tenant/{folder}/", $"tenants/{folder}/", $"hrm.device.{folder}." })
            {
                if (await fx.Secrets.CountFolderAsync(kept, Ct) > 0)
                {
                    found.Add("secrets " + kept);
                }
            }
        }

        found.AddRange(Directory.GetFiles(Backups).Select(Path.GetFileName).Where(f => f!.StartsWith(code + "-", StringComparison.Ordinal) || f.StartsWith($"env_{code}-", StringComparison.Ordinal))!);
        if (await TextAsync("select count(*)::text from cp.tenant_domains d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and coalesce(d.domain_state, 'active') <> 'removed'", code) is var addresses and not "0")
        {
            found.Add(addresses + " addresses");
        }

        return found;
    }

    [Fact]
    public async Task G19_FR_ADM_PLT_11_FR_KRN_TEN_10_two_people_close_and_delete_a_customer_and_nothing_of_them_is_left_but_the_signed_certificate()
    {
        var p = await PeopleAsync();
        var code = await CustomerAsync();
        var neighbour = await CustomerAsync(code + "x"); // a code that begins alike
        var untouched = await TracesAsync(neighbour);
        Assert.True((await TracesAsync(code)).Count > 12);

        // Closing: asked by provisioning, never approved by the same person or by somebody without the right, and only then the customer is locked.
        var close = await h.PostConsoleAsync(Of(code, "/close-request"), CloseBody(), p.Provisioning.AccessToken, Ct);
        Assert.True(close.Status == HttpStatusCode.Created, close.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync(Of(code, "/close-request"), CloseBody(), p.Admin.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ApproveAsync(code, PlatformRequestKinds.TenantClose, p.Provisioning)).Status);
        Assert.Equal("active", await TextAsync("select status from cp.tenants where code = $1", code));
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(code, PlatformRequestKinds.TenantClose, p.Admin)).Status);
        var locked = await h.GetAsync(TenancyFixture.HostOf(code), "/api/org/companies", fx.Token(code), Ct);
        Assert.True(locked.Status == HttpStatusCode.Forbidden && locked.Body.Contains("errors.tenant", StringComparison.Ordinal), locked.Body);
        var notice = Assert.Single(h.Mail.To("amina@customer.test"));
        Assert.Contains("Nothing is deleted before", notice.TextBody, StringComparison.Ordinal);
        Assert.Contains("سے پہلے کچھ حذف نہیں", notice.TextBody, StringComparison.Ordinal);

        // A backup made from the closed customer is destroyed with them; the neighbour's stays.
        foreach (var c in new[] { code, neighbour })
        {
            Assert.Equal(HttpStatusCode.Accepted, (await h.PostConsoleAsync($"/api/platform/customers/{c}/backup", null, (await h.PersonAsync(PlatformRoles.Support, Ct)).AccessToken, Ct)).Status);
        }

        while (Directory.GetFiles(Backups, "*.erpbak").Length < 2 || await TextAsync("select count(*)::text from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code in ($1, $2) and d.last_backup_at is not null", code, neighbour) != "2")
        {
            await Task.Delay(200, Ct);
        }

        // A backup under an odd name is still the customer's: whose it is stands inside, encrypted.
        File.Copy(Directory.GetFiles(Backups, code + "-*.erpbak").Single(), Path.Combine(Backups, "before-the-upgrade.erpbak"));
        untouched = await TracesAsync(neighbour);

        // The page is tested with these answers (R-3441).
        await SameAsync("leaving-closed", Of(code), p, "status", "customerStatus", "unmet", "steps");
        await CopyAndCountAsync(code, p);
        await DaysAsync(KeepDays + 1, p);
        await ApprovedDeletionAsync(code, p);
        await SameAsync("leaving-approved", Of(code), p, "status", "kind", "customerStatus", "unmet", "state", "via");
        Assert.Equal("ready", await TextAsync("select d.status from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", code)); // the approval deleted nothing

        // Started by a platform admin who types the code; provisioning, who asked, may not.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync(Of(code, "/delete"), new { code }, p.Provisioning.AccessToken, Ct)).Status);
        Assert.Equal("errors.platform.offboarding.type_the_code", (await h.PostConsoleAsync(Of(code, "/delete"), new { code = neighbour }, p.Admin.AccessToken, Ct)).Text("title"));
        var ended = await DeleteAsync(code, p);
        Assert.True(ended.GetProperty("closing").GetProperty("status").GetString() == "deleted", ended.ToString());
        Assert.Equal(OffboardingSteps.All.Skip(1), ended.GetProperty("closing").GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("step").GetString()));

        await SameAsync("leaving-deleted", Of(code), p, "status", "customerStatus", "step");
        await SameAsync("leaving-certificate", Of(code, "/certificate"), p, "kept", "state");

        Assert.Empty(await TracesAsync(code));
        Assert.False(File.Exists(Path.Combine(Backups, "before-the-upgrade.erpbak")));
        Assert.Equal(untouched, await TracesAsync(neighbour));
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(TenancyFixture.HostOf(code), "/api/kernel/me", fx.Token(code), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(TenancyFixture.HostOf(neighbour), "/api/org/companies", fx.Token(neighbour), Ct)).Status);
        Assert.Equal("0", await TextAsync("select count(*)::text from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and (d.status <> 'retired' or d.outbound_allowlist is not null or d.masking_report is not null)", code));

        // The certificate: the counts of what there was, who did it, what is kept; signed, sent to the contact, and checkable with the public key alone.
        var answer = await h.GetConsoleAsync(Of(code, "/certificate"), p.Provisioning.AccessToken, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var certificate = answer.Json.GetProperty("certificate");
        var destroyed = certificate.GetProperty("destroyed");
        Assert.Equal((4, 6, 2, 4, 1), (destroyed.GetProperty("databases").GetInt32(), destroyed.GetProperty("logins").GetInt32(), destroyed.GetProperty("backups").GetInt32(), destroyed.GetProperty("files").GetInt32(), destroyed.GetProperty("exchange_files").GetInt32()));
        Assert.Equal("Test provisioning", certificate.GetProperty("deleted").GetProperty("asked_by").GetString());
        Assert.Equal("Test platform_admin", certificate.GetProperty("deleted").GetProperty("approved_by").GetString());
        Assert.Equal(KeepDays, certificate.GetProperty("deleted").GetProperty("legal_keep_days").GetInt32());
        Assert.Equal("declined", certificate.GetProperty("copy").GetProperty("state").GetString());
        using (var key = System.Security.Cryptography.ECDsa.Create())
        {
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(answer.Text("publicKey")!), out _);
            var signed = Kernel.Infrastructure.ControlPlane.Entitlements.CanonicalJson.Bytes(System.Text.Json.Nodes.JsonNode.Parse(certificate.GetRawText()));
            var signature = Convert.FromBase64String(answer.Text("signature")!);
            Assert.Equal(signed, Convert.FromBase64String(answer.Text("signedText")!));
            Assert.True(key.VerifyData(signed, signature, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence));
        }

        var number = answer.Text("number")!;
        Assert.Contains(h.Mail.To("amina@customer.test"), m => m.Subject!.Contains(number, StringComparison.Ordinal) && m.TextBody!.Contains("\"signature\"", StringComparison.Ordinal));

        // The code is never given to somebody else, the vendor's log knows every step, and copies elsewhere are confirmed only after their last day.
        await Assert.ThrowsAnyAsync<Exception>(() => fx.ProvisionAsync(code, Ct));
        Assert.Equal("1", await TextAsync("select count(*)::text from cp.platform_audit a join cp.tenants t on t.id = a.tenant_id where t.code = $1 and a.action = 'tenant.deleted'", code));
        Assert.Equal("errors.platform.offboarding.outside_not_yet", (await h.PostConsoleAsync(Of(code, "/outside-confirmed"), new { note = "all overwritten" }, p.Provisioning.AccessToken, Ct)).Text("title"));
        await DaysAsync(401, p);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync(Of(code, "/outside-confirmed"), new { note = "all overwritten" }, p.Provisioning.AccessToken, Ct)).Status);
    }

    [Fact]
    public async Task G19_R_3373_R_3374_every_condition_of_a_deletion_refuses_by_itself()
    {
        var p = await PeopleAsync();
        var code = await CustomerAsync();
        async Task<List<string?>> RefusedAsync(object? body = null)
        {
            var asked = await h.PostConsoleAsync(Of(code, "/delete-request"), body ?? DeleteBody(), p.Provisioning.AccessToken, Ct);
            Assert.True(asked.Status is HttpStatusCode.Conflict or HttpStatusCode.BadRequest, asked.Body);
            return [.. asked.Json.GetProperty("errors").EnumerateArray().Select(e => e.GetString())];
        }

        Assert.Equal(["errors.platform.offboarding.not_closed"], await RefusedAsync());
        await CloseAsync(code, p, agreed: DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime).AddDays(60));
        Assert.Equal(["errors.platform.offboarding.too_early", "errors.platform.offboarding.copy_missing", "errors.platform.offboarding.holds_not_counted"], await RefusedAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync(Of(code, "/copy-statement"), new { state = "declined", statement = "no" }, p.Provisioning.AccessToken, Ct)).Status);
        await CopyAndCountAsync(code, p);
        Assert.Equal(["errors.platform.offboarding.too_early"], await RefusedAsync());

        // After the legal period, but before the day agreed with the customer; then on that day.
        await DaysAsync(KeepDays + 2, p);
        Assert.Equal(["errors.platform.offboarding.too_early"], await RefusedAsync());
        await DaysAsync(60 - KeepDays, p);
        Assert.Equal(["errors.platform.offboarding.holds_not_settled"], await RefusedAsync(DeleteBody(settled: false)));
        Assert.Equal(["errors.platform.offboarding.holds_not_settled"], await RefusedAsync(DeleteBody(held: 3)));
        Assert.Equal(["errors.platform.offboarding.outside_copies"], await RefusedAsync(new { reason = "x", filesHeld = 0, holdsSettled = true, noOutsideCopies = true }));

        // A legal hold refuses the request, and ends one that was approved.
        await ApprovedDeletionAsync(code, p);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = true, reason = "court order" }, p.Admin.AccessToken, Ct)).Status);
        Assert.Equal("withdrawn", await TextAsync("select status from cp.platform_requests where id = $1::uuid", (await OpenRequestAsync(code, PlatformRequestKinds.TenantDelete)).ToString()));
        Assert.Equal(["errors.platform.offboarding.legal_hold"], await RefusedAsync());
        Assert.Equal("errors.platform.offboarding.legal_hold", (await StartDeletionAsync(code, p)).Text("title"));
        await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = false, reason = "lifted" }, p.Admin.AccessToken, Ct);
        Assert.Equal("errors.platform.offboarding.no_approval", (await StartDeletionAsync(code, p)).Text("title"));

        // A changed statement about the copy ends an approved deletion too, and an approval is refused when the state changed since it was asked.
        await ApprovedDeletionAsync(code, p);
        await h.PostConsoleAsync(Of(code, "/copy-statement"), new { state = "received", statement = "Handed over on a disk on 5 July, signed by Amina Shah." }, p.Provisioning.AccessToken, Ct);
        Assert.Equal("errors.platform.offboarding.no_approval", (await StartDeletionAsync(code, p)).Text("title"));
        Assert.Equal(HttpStatusCode.Created, (await h.PostConsoleAsync(Of(code, "/delete-request"), DeleteBody(), p.Provisioning.AccessToken, Ct)).Status);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases d set files_held = 1 from cp.tenants t where t.id = d.tenant_id and t.code = $1", Ct, code);
        }

        Assert.Equal("errors.platform.offboarding.more_holds", (await ApproveAsync(code, PlatformRequestKinds.TenantDelete, p.Admin)).Text("title"));
        Assert.Equal("pending", await TextAsync("select status from cp.platform_requests where id = $1::uuid", (await OpenRequestAsync(code, PlatformRequestKinds.TenantDelete)).ToString()));
        Assert.True((await TracesAsync(code)).Count > 12); // nothing was touched by any of it
    }

    [Fact]
    public async Task G19_R_3373_without_the_legal_period_nothing_is_deleted_whatever_else_is_settled()
    {
        await using var bare = await StartAsync("forever"); // neither a number nor missing: not a period
        var own = h;
        h = bare;
        try
        {
            var p = await PeopleAsync();
            var code = await ReadyAsync(p);
            await DaysAsync(4000, p);
            var asked = await h.PostConsoleAsync(Of(code, "/delete-request"), DeleteBody(), p.Provisioning.AccessToken, Ct);
            Assert.Equal((HttpStatusCode.Conflict, "errors.platform.offboarding.keep_not_set"), (asked.Status, asked.Text("title")));
            Assert.Equal(JsonValueKind.Null, (await h.GetConsoleAsync(Of(code), p.Admin.AccessToken, Ct)).Json.GetProperty("firstDay").ValueKind);
        }
        finally
        {
            h = own;
        }
    }

    [Fact]
    public async Task G19_R_3372_a_customer_who_stays_is_opened_again_by_two_people_and_a_new_closing_starts_the_time_again()
    {
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        await ApprovedDeletionAsync(code, p);
        Assert.Equal(HttpStatusCode.Created, (await h.PostConsoleAsync($"/api/platform/customers/{code}/resume-request", new { reason = "they stay" }, p.Provisioning.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ApproveAsync(code, PlatformRequestKinds.TenantResume, p.Provisioning)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(code, PlatformRequestKinds.TenantResume, p.Admin)).Status);
        Assert.Equal("active", await TextAsync("select status from cp.tenants where code = $1", code));
        Assert.Equal("withdrawn", await TextAsync("select status from cp.platform_requests where id = $1::uuid", (await OpenRequestAsync(code, PlatformRequestKinds.TenantDelete)).ToString()));
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(TenancyFixture.HostOf(code), "/api/org/companies", fx.Token(code), Ct)).Status);
        Assert.Equal("errors.platform.offboarding.not_closed", (await StartDeletionAsync(code, p)).Text("title"));

        await CloseAsync(code, p);
        var view = (await h.GetConsoleAsync(Of(code), p.Admin.AccessToken, Ct)).Json;
        Assert.Contains("errors.platform.offboarding.too_early", view.GetProperty("unmet").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("errors.platform.offboarding.copy_missing", view.GetProperty("unmet").EnumerateArray().Select(e => e.GetString())); // the earlier statement was about the earlier closing
    }

    [Fact]
    public async Task G19_R_3376_a_deletion_that_stops_after_any_step_goes_on_and_ends_the_same_way_and_a_legal_hold_stops_it()
    {
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        await ApprovedDeletionAsync(code, p);

        // Before anything was touched: a server that does not answer, a backup nobody can say whose it is. The customer is whole and can still stay.
        await File.WriteAllTextAsync(Path.Combine(Backups, "somebody.erpbak"), "not a backup", Ct);
        var whole = await TracesAsync(code);
        var refused = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.Equal(("closed", "backup_unreadable", "somebody.erpbak"), (refused.GetProperty("status").GetString(), refused.GetProperty("errorCode").GetString(), refused.GetProperty("places")[0].GetString()));
        File.Delete(Path.Combine(Backups, "somebody.erpbak"));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.db_clusters (id, name, region_code, host, port, max_databases, admin_secret_ref, status, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), 'silent-' || $2, region_code, host, 1, max_databases, admin_secret_ref, 'active', created_at, created_by, updated_at, updated_by from cp.db_clusters where name = $1
                """, Ct, fx.ClusterName, code);
            Assert.Equal("server_unreachable", (await DeleteAsync(code, p)).GetProperty("closing").GetProperty("errorCode").GetString());
            await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set status = 'retired' where name = 'silent-' || $1", Ct, code);
        }

        Assert.Equal(whole, await TracesAsync(code));

        // Every step is interrupted once, before and after it did its work; each start goes on.
        foreach (var step in OffboardingSteps.All.Skip(1))
        {
            _before = (at, _) => at == step ? throw new IOException("the host stopped") : Task.CompletedTask;
            var stopped = (await DeleteAsync(code, p)).GetProperty("closing");
            Assert.True(stopped.GetProperty("status").GetString() == "deleting" && stopped.GetProperty("errorCode").GetString() == "failed", stopped.ToString());
            if (step == OffboardingSteps.Files)
            {
                _before = null;
                Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = true, reason = "court order" }, p.Admin.AccessToken, Ct)).Status);
                Assert.Equal("errors.platform.offboarding.legal_hold", (await StartDeletionAsync(code, p)).Text("title"));
                Assert.Contains(await TracesAsync(code), t => t.Contains("tenants", StringComparison.Ordinal)); // the files are still there
                await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = false, reason = "lifted" }, p.Admin.AccessToken, Ct);
            }
        }

        // It cannot be taken back any more: the resume is refused, by the approval at the latest.
        await h.PostConsoleAsync($"/api/platform/customers/{code}/resume-request", new { reason = "they stay" }, p.Provisioning.AccessToken, Ct);
        Assert.Equal("errors.platform.offboarding.begun", (await ApproveAsync(code, PlatformRequestKinds.TenantResume, p.Admin)).Text("title"));

        // Something came back while the last look ran: the customer does not count as deleted, and the next start removes it.
        _before = async (at, ct) =>
        {
            if (at == OffboardingSteps.Check)
            {
                await Files.PutAsync($"tenants/{code}/files/late", [1], ct);
            }
        };
        var left = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.Equal(("deleting", "left_over", "files"), (left.GetProperty("status").GetString(), left.GetProperty("errorCode").GetString(), left.GetProperty("places")[0].GetString()));
        _before = null;
        var ended = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.True(ended.GetProperty("status").GetString() == "deleted", ended.ToString());
        Assert.Empty(await TracesAsync(code));
        Assert.Equal(4, ended.GetProperty("found").GetProperty("databases").GetInt64()); // what there was at the beginning, not what the last start found
        var certificate = (await h.GetConsoleAsync(Of(code, "/certificate"), p.Admin.AccessToken, Ct)).Json.GetProperty("certificate");
        Assert.Contains($"silent-{code}", certificate.GetProperty("servers_not_seen").EnumerateArray().Select(s => s.GetString()));
    }

    [Fact]
    public async Task G19_R_3375_a_file_the_customer_puts_on_hold_after_the_count_stops_the_deletion()
    {
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        await using (var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            async Task HoldAsync(string reason) => await TenancyFixture.ExecAsync(c, """
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason, key_version, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), c.id, 'org.companies', c.id, 'x.pdf', 'application/pdf', 1, 'x', gen_random_uuid()::text, 1, false, 'clean', true, $1, 1, now(), c.created_by, now(), c.created_by from org.companies c limit 1
                """, Ct, reason);
            await HoldAsync("hrm.tasks/" + Guid.NewGuid()); // the product's own hold is nobody's claim
            await HoldAsync("Labour court, case 12");
            await CountAsync(code, p);
            Assert.Equal(1, (await h.GetConsoleAsync(Of(code), p.Admin.AccessToken, Ct)).Json.GetProperty("filesHeld").GetInt32());
            await ApprovedDeletionAsync(code, p, held: 1);
            await HoldAsync("Labour court, case 13");
        }

        // The same server is registered under a second name that sorts first, so the look finds the database under that one; the holds are counted all the same.
        var server = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString);
        await new Kernel.Infrastructure.ControlPlane.Platform.ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddClusterAsync(fx.Admin, "a-twin-" + code, "pk-1", server.Host!, server.Port, 50,
            new Kernel.Infrastructure.ControlPlane.Secrets.DatabaseCredential(server.Username!, server.Password!), Ct);
        var stopped = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.Equal(("closed", "more_holds"), (stopped.GetProperty("status").GetString(), stopped.GetProperty("errorCode").GetString()));
        Assert.Equal("approved", await TextAsync("select status from cp.platform_requests where id = $1::uuid", (await OpenRequestAsync(code, PlatformRequestKinds.TenantDelete)).ToString()));
        Assert.True((await TracesAsync(code)).Count > 12);

        // A database that cannot be read is "not counted", never "none": the deletion stops while everything is still there.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases d set database_name = 'erp_gone_' || $1 from cp.tenants t where t.id = d.tenant_id and t.code = $1 and d.env_type = 'production'", Ct, code);
        }

        stopped = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.Equal(("closed", "server_unreachable"), (stopped.GetProperty("status").GetString(), stopped.GetProperty("errorCode").GetString()));
        Assert.True((await TracesAsync(code)).Count > 12);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases d set database_name = 'erp_t_' || $1 from cp.tenants t where t.id = d.tenant_id and t.code = $1 and d.env_type = 'production'", Ct, code);
        }
    }

    [Fact]
    public async Task G19_R_3378_after_a_restore_from_before_the_deletion_the_signed_certificate_lets_it_be_repeated_without_a_new_waiting_time()
    {
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        await ApprovedDeletionAsync(code, p);
        Assert.Equal("deleted", (await DeleteAsync(code, p)).GetProperty("closing").GetProperty("status").GetString());
        var kept = (await h.GetConsoleAsync(Of(code, "/certificate"), p.Admin.AccessToken, Ct)).Body;

        // The machine was put back to a backup from before: the registry says "active" again, the files are back.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "delete from cp.tenant_offboardings where tenant_id = (select id from cp.tenants where code = $1)", Ct, code);
            await TenancyFixture.ExecAsync(cp, "update cp.tenants set status = 'active' where code = $1", Ct, code);
        }

        await Files.PutAsync($"tenants/{code}/files/back", [1], Ct);
        var forged = await h.PostConsoleAsync(Of(code, "/close-request"), CloseBody(certificate: kept.Replace("declined", "received", StringComparison.Ordinal)), p.Provisioning.AccessToken, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.platform.offboarding.certificate_invalid"), (forged.Status, forged.Text("title")));
        var other = await CustomerAsync();
        Assert.Equal("errors.platform.offboarding.certificate_invalid", (await h.PostConsoleAsync(Of(other, "/close-request"), CloseBody(certificate: kept), p.Provisioning.AccessToken, Ct)).Text("title"));

        await CloseAsync(code, p, certificate: kept);
        await ApprovedDeletionAsync(code, p);
        var again = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.True(again.GetProperty("status").GetString() == "deleted", again.ToString());
        Assert.False(string.IsNullOrEmpty(again.GetProperty("repeatsCertificateNo").GetString()));
        Assert.Empty(await TracesAsync(code));
    }

    [Fact]
    public async Task G19_R_3379_FR_KRN_TEN_06_a_move_to_another_server_is_asked_approved_and_started_on_the_console()
    {
        var p = await PeopleAsync();
        var code = "mc" + Guid.NewGuid().ToString("N")[..8];
        await fx.ProvisionAsync(code, Ct);
        var target = "g19-" + code;
        var server = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString);
        await new Kernel.Infrastructure.ControlPlane.Platform.ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddClusterAsync(fx.Admin, target, "pk-1", server.Host!, server.Port, 50,
            new Kernel.Infrastructure.ControlPlane.Secrets.DatabaseCredential(server.Username!, server.Password!), Ct);
        var path = $"/api/platform/customers/{code}";
        Assert.Equal("errors.platform.request_not_approved", (await h.PostConsoleAsync(path + "/move", new { }, p.Provisioning.AccessToken, Ct)).Text("title"));
        var asked = await h.PostConsoleAsync(path + "/move-request", new { toCluster = target, reason = "capacity" }, p.Provisioning.AccessToken, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync(path + "/move-request", new { toCluster = target, reason = "again" }, p.Provisioning.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(code, PlatformRequestKinds.TenantMove, p.Admin)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync(path + "/move-abort", new { reason = "nothing runs" }, p.Provisioning.AccessToken, Ct)).Status);
        var started = await h.PostConsoleAsync(path + "/move", new { }, p.Provisioning.AccessToken, Ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        Answer state;
        while ((state = await h.GetConsoleAsync(path + "/move", p.Provisioning.AccessToken, Ct)).Json.GetProperty("run").GetProperty("status").GetString() == "running")
        {
            await Task.Delay(200, Ct);
        }

        Assert.True(state.Json.GetProperty("run").GetProperty("status").GetString() == "succeeded", state.Body);
        Assert.Equal((target, false, JsonValueKind.Null), (state.Text("cluster"), state.Json.GetProperty("cutOff").GetBoolean(), state.Json.GetProperty("approvedTo").ValueKind));
        Assert.Equal(target, await TextAsync("select c.name from cp.tenant_databases d join cp.db_clusters c on c.id = d.db_cluster_id join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", code));

        await SameAsync("leaving-move", path + "/move", p, "status");
        await SameAsync("leaving-moves", path + "/moves", p, "status");

        // The database left on the old server belongs to the customer: when they leave, it goes too.
        await CloseAsync(code, p);
        await CopyAndCountAsync(code, p);
        await DaysAsync(KeepDays + 1, p);
        await ApprovedDeletionAsync(code, p);
        var ended = (await DeleteAsync(code, p)).GetProperty("closing");
        Assert.True(ended.GetProperty("status").GetString() == "deleted", ended.ToString());
        Assert.Empty(await TracesAsync(code));
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set status = 'retired' where name = $1", Ct, target);
    }

    [Fact]
    public async Task G19_FR_KRN_TEN_10_the_signing_key_stays_when_the_console_keys_are_renewed()
    {
        await TokenSigningKeys.EnsureAsync(fx.Secrets, "dc-" + fx.Suffix, TokenSigningKeys.CertificatePrefix, Ct);
        var before = (await TokenSigningKeys.LoadAsync(fx.Secrets, TokenSigningKeys.CertificatePrefix, Ct))!.Current.KeyId;
        await TokenSigningKeys.EnsureAsync(fx.Secrets, "dc-other", TokenSigningKeys.CertificatePrefix, Ct);
        Assert.Equal(before, (await TokenSigningKeys.LoadAsync(fx.Secrets, TokenSigningKeys.CertificatePrefix, Ct))!.Current.KeyId);
    }
}
