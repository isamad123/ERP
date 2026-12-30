using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// The provisioning wizard, backup and legal hold of the vendor console (slice S1.17b Build items 7 and 9; FR-ADM-PLT-02, -11; rulings Q6, Q8): a provisioning
/// person creates a customer, sees each step and the smoke test pass, a failed step shows which and the same call retries it; the first administrator's
/// invitation goes out by e-mail and is never shown; legal hold is a platform admin's; a backup runs in the background and is in the audit.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformOperationsTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartOperationsAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    private static string NewCode() => "w" + Guid.NewGuid().ToString("N")[..8];

    private object WizardBody(string code, IReadOnlyList<string>? modules = null, string? cluster = null)
    {
        var request = fx.Request(code, modules ?? ["hrm"]);
        return new
        {
            code, name = request.Name, legalName = request.LegalName, regionCode = request.RegionCode, countryCode = "PK", currencyCode = "PKR", sizeProfile = "sme",
            cluster = cluster ?? fx.ClusterName, hosts = request.Hosts, adminEmail = request.AdminEmail, adminName = request.AdminDisplayName, signedEntitlementJson = request.SignedEntitlementJson,
        };
    }

    private async Task<JsonElement> WaitAsync(string code, PlatformPerson person, CancellationToken ct)
    {
        while (true)
        {
            var state = await h.GetConsoleAsync($"/api/platform/customers/{code}/provisioning", person.AccessToken, ct);
            Assert.Equal(HttpStatusCode.OK, state.Status);
            if (state.Text("status") != "running")
            {
                return state.Json;
            }

            await Task.Delay(300, ct);
        }
    }

    [Fact]
    public async Task FR_ADM_PLT_02_a_provisioning_person_creates_a_customer_sees_its_steps_and_the_smoke_test_passes()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var code = NewCode();
        fx.Track(code);

        // The wizard's first two steps: the clusters and the three edition templates written out for this code (the issuer signs one; the last step uploads it).
        Assert.Contains(JsonSerializer.Deserialize<JsonElement>((await h.GetConsoleAsync("/api/platform/clusters", person.AccessToken, ct)).Body).EnumerateArray(), c => c.GetProperty("name").GetString() == fx.ClusterName);
        var drafts = (await h.GetConsoleAsync($"/api/platform/edition-drafts?code={code}", person.AccessToken, ct)).Json;
        Assert.Equal(["starter", "business", "enterprise"], drafts.EnumerateArray().Select(d => d.GetProperty("edition").GetString()));
        Assert.Equal(code, drafts[0].GetProperty("payload").GetProperty("tenant").GetString());

        // A detail the form could get wrong is refused with the fields named; nothing starts.
        var bad = await h.PostConsoleAsync("/api/platform/customers", new { code = "X", name = "", cluster = "nope" }, person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("code", bad.Json.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("cluster", bad.Json.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));

        // The console's own host name is never a customer domain.
        var onConsole = (await h.PostConsoleAsync("/api/platform/customers", new { code, name = "N", legalName = "N", regionCode = "pk-1", countryCode = "PK", currencyCode = "PKR", sizeProfile = "sme", cluster = fx.ClusterName,
            hosts = new[] { TenancyFixture.ConsoleHost }, adminEmail = "a@" + code + ".example.test", adminName = "A", signedEntitlementJson = fx.Request(code).SignedEntitlementJson }, person.AccessToken, ct));
        Assert.Contains("hosts", onConsole.Json.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));

        var started = await h.PostConsoleAsync("/api/platform/customers", WizardBody(code), person.AccessToken, ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        var done = await WaitAsync(code, person, ct);
        Assert.True(done.GetProperty("status").GetString() == "succeeded", done.ToString());
        Assert.Equal(TenantProvisioner.Steps.Append("invitation"), done.GetProperty("done").EnumerateArray().Select(d => d.GetString()));
        var smoke = done.GetProperty("smoke");
        Assert.True(smoke.GetProperty("passed").GetBoolean(), smoke.ToString());
        Assert.Equal(["domains", "database", "health", "sign_in_page", "invitation"], smoke.GetProperty("checks").EnumerateArray().Select(k => k.GetProperty("name").GetString()));

        // The first administrator's invitation went by e-mail to that person (the link is on the customer's own host) and nowhere else.
        var invitation = Assert.Single(h.Mail.To("admin@" + code + ".example.test"));
        Assert.Contains($"https://{TenancyFixture.HostOf(code)}/activate?token=", invitation.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", started.Body + done, StringComparison.Ordinal);

        // The customer is in the list, active, with its modules, and the audit has every step and the start by this person.
        var list = await h.GetConsoleAsync($"/api/platform/customers?q={code}", person.AccessToken, ct);
        var row = list.Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code);
        Assert.Equal("active", row.GetProperty("status").GetString());
        Assert.Equal(["hrm", "kernel"], row.GetProperty("modules").EnumerateArray().Select(m => m.GetString()));
        var audit = (await h.AuditOfAsync(person.Id, ct)).Select(a => a.Action).ToList();
        Assert.Contains("platform.provision.start", audit);
        Assert.Contains("tenant.provision.activate", audit);
        Assert.Contains("platform.provision.done", audit);

        // The smoke test can be run again later; running the same wizard call again for an active customer changes nothing.
        Assert.True((await h.PostConsoleAsync($"/api/platform/customers/{code}/smoke-test", new { }, person.AccessToken, ct)).Json.GetProperty("passed").GetBoolean());
        await h.PostConsoleAsync("/api/platform/customers", WizardBody(code), person.AccessToken, ct);
        Assert.Equal("succeeded", (await WaitAsync(code, person, ct)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task FR_ADM_PLT_02_a_failed_step_shows_which_step_and_the_same_call_retries_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var code = NewCode();
        fx.Track(code);

        // A cluster whose address is wrong: the customer is registered, then creating its database fails.
        var cluster = "bad-" + Guid.NewGuid().ToString("N")[..6];
        await using (var cp = await h.OpenControlPlaneAsync(ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.db_clusters (id, name, region_code, host, port, max_databases, admin_secret_ref, status, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), $2, region_code, host, 1, max_databases, admin_secret_ref, status, created_at, created_by, updated_at, updated_by from cp.db_clusters where name = $1
                """, ct, fx.ClusterName, cluster);
        }

        await fx.Secrets.PutAsync($"cluster/{cluster}/console", (await fx.Secrets.GetAsync($"cluster/{fx.ClusterName}/console", ct))!, ct); // as `cluster credentials` leaves it (X2, R-3340)

        Assert.Equal(HttpStatusCode.Accepted, (await h.PostConsoleAsync("/api/platform/customers", WizardBody(code, cluster: cluster), person.AccessToken, ct)).Status);
        var failed = await WaitAsync(code, person, ct);
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Equal("database", failed.GetProperty("failedStep").GetString());
        Assert.Equal(["register"], failed.GetProperty("done").EnumerateArray().Select(d => d.GetString()));
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("error").GetString()));
        var row = (await h.GetConsoleAsync($"/api/platform/customers?q={code}", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code);
        Assert.Equal("provisioning", row.GetProperty("status").GetString());

        // The operator fixes the address; "retry" is the same call and resumes where it stopped.
        await using (var cp = await h.OpenControlPlaneAsync(ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set port = (select port from cp.db_clusters where name = $1) where name = $2", ct, fx.ClusterName, cluster);
        }

        Assert.Equal(HttpStatusCode.Accepted, (await h.PostConsoleAsync("/api/platform/customers", WizardBody(code, cluster: cluster), person.AccessToken, ct)).Status);
        var done = await WaitAsync(code, person, ct);
        Assert.True(done.GetProperty("status").GetString() == "succeeded", done.ToString());
        Assert.Equal("active", (await h.GetConsoleAsync($"/api/platform/customers?q={code}", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code).GetProperty("status").GetString());
    }

    [Fact]
    public async Task FR_ADM_PLT_11_only_provisioning_creates_customers_and_legal_hold_is_a_platform_admins_with_a_reason()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = fx.CodeA;
        foreach (var role in new[] { PlatformRoles.Support, PlatformRoles.Licensing, PlatformRoles.ReadOnly, PlatformRoles.PlatformAdmin })
        {
            var person = await h.PersonAsync(role, ct);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync("/api/platform/customers", WizardBody(NewCode()), person.AccessToken, ct)).Status);
            Assert.Equal(role == PlatformRoles.PlatformAdmin ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
                (await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = true, reason = "court order 7" }, person.AccessToken, ct)).Status);
        }

        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = false }, admin.AccessToken, ct)).Status); // a reason is needed
        Assert.True((await h.GetConsoleAsync($"/api/platform/customers/{code}", admin.AccessToken, ct)).Json.GetProperty("row").GetProperty("legalHold").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/customers/{code}/legal-hold", new { hold = false, reason = "released by counsel" }, admin.AccessToken, ct)).Status);
        Assert.False((await h.GetConsoleAsync($"/api/platform/customers/{code}", admin.AccessToken, ct)).Json.GetProperty("row").GetProperty("legalHold").GetBoolean());
        var audit = (await h.AuditOfAsync(admin.Id, ct)).Select(a => a.Action).ToList();
        Assert.Contains("tenant.legal_hold_off", audit);
        Assert.Contains("platform.legal_hold", audit);
    }

    [Fact]
    public async Task FR_ADM_PLT_11_backup_now_runs_in_the_background_and_is_in_the_customers_backup_history()
    {
        var ct = TestContext.Current.CancellationToken;
        var support = await h.PersonAsync(PlatformRoles.Support, ct);
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/customers/{fx.CodeB}/backup", new { }, provisioning.AccessToken, ct)).Status); // backups are support's
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostConsoleAsync("/api/platform/customers/nobody/backup", new { }, support.AccessToken, ct)).Status);

        var started = await h.PostConsoleAsync($"/api/platform/customers/{fx.CodeB}/backup", new { }, support.AccessToken, ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        JsonElement state;
        while ((state = (await h.GetConsoleAsync($"/api/platform/customers/{fx.CodeB}/backup", support.AccessToken, ct)).Json).GetProperty("status").GetString() == "running")
        {
            await Task.Delay(300, ct);
        }

        Assert.True(state.GetProperty("status").GetString() == "succeeded", state.ToString());
        var history = (await h.GetConsoleAsync($"/api/platform/customers/{fx.CodeB}/backups", support.AccessToken, ct)).Json.EnumerateArray().ToList();
        Assert.Contains(history, b => b.GetProperty("action").GetString() == "tenant.backup" && b.GetProperty("by").GetString() == support.Email);
        Assert.NotNull((await new TenantLifecycle(fx.Options, fx.Clock).ListAsync(ct)).Single(r => r.Code == fx.CodeB).LastBackupAt);
        Assert.Single(Directory.GetFiles(Path.Combine(h.WebRoot!, "backups"), fx.CodeB + "-*.erpbak"));
    }

    [Fact]
    public async Task FR_ADM_PLT_11_without_a_backup_folder_and_key_the_console_says_so_instead_of_pretending()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var bare = await PlatformHarness.StartOperationsAsync(fx, ct, backups: false);
        var support = await bare.PersonAsync(PlatformRoles.Support, ct);
        var answer = await bare.PostConsoleAsync($"/api/platform/customers/{fx.CodeB}/backup", new { }, support.AccessToken, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
        Assert.Equal("errors.platform.backup_not_configured", answer.Json.GetProperty("title").GetString());
        Assert.Contains(await bare.AuditOfAsync(support.Id, ct), a => a is ("platform.backup.start", "refused", _, _));
    }

    [Fact]
    public async Task FR_KRN_TEN_03_S117b_the_second_control_plane_login_changes_customers_but_never_deletes_or_rewrites_the_audit_or_the_people()
    {
        var ct = TestContext.Current.CancellationToken;
        var login = "erp_cpcon_" + fx.Suffix;
        await using (var admin = new Npgsql.NpgsqlConnection(fx.AdminConnectionString))
        {
            await admin.OpenAsync(ct);
            await TenancyFixture.ExecAsync(admin, $"create role {login} login password 'cp-console-test' in role {ControlPlaneAdmin.ConsoleRole}", ct);
        }

        try
        {
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(fx.Options.ConnectionString) { Username = login, Password = "cp-console-test" }.ConnectionString;
            await using var limited = new Npgsql.NpgsqlConnection(connection);
            await limited.OpenAsync(ct);
            foreach (var (table, privileges) in ControlPlaneAdmin.ConsoleGrants)
            {
                foreach (var privilege in new[] { "select", "insert", "update", "delete" })
                {
                    var expected = privileges.Split(',', StringSplitOptions.TrimEntries).Contains(privilege, StringComparer.Ordinal);
                    Assert.Equal(expected, await TenancyFixture.CountAsync(limited, $"select case when has_table_privilege(current_user, '{table}', '{privilege}') then 1 else 0 end", ct) == 1);
                }
            }

            // Tables outside the list stay closed, in particular the people and sessions of the console itself.
            foreach (var closed in new[] { "cp.platform_credentials", "cp.platform_sessions", "cp.platform_requests", "cp.schema_history" })
            {
                var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => TenancyFixture.CountAsync(limited, "select count(*) from " + closed, ct));
                Assert.Equal(Npgsql.PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
            }
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            await using var admin = new Npgsql.NpgsqlConnection(fx.AdminConnectionString);
            await admin.OpenAsync(ct);
            await TenancyFixture.ExecAsync(admin, $"drop role if exists {login}", ct);
        }
    }
}
