using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// Entitlement changes and lifecycle actions with a second person's approval (slice S1.17b Build items 8 and 9; FR-ADM-PLT-03, -11; rulings Q7, Q8): a licensing
/// person drafts a change from the entitlement in force, sees the difference, asks; the same person cannot approve it; a platform admin does; the change is
/// applied only from the issuer's signed file carrying exactly the approved payload; the history names both people. Suspend and resume work the same way.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformEntitlementTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Hrm = ["hrm"];
    private static readonly string[] Nope = ["nope"];
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartOperationsAsync(fx, TestContext.Current.CancellationToken, backups: false);

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    private async Task<string> CustomerAsync(IReadOnlyList<string> modules, CancellationToken ct)
    {
        var code = "e" + Guid.NewGuid().ToString("N")[..8];
        fx.Track(code);
        await fx.Provisioner().ProvisionAsync(fx.Admin, fx.Request(code, modules), null, ct);
        return code;
    }

    [Fact]
    public async Task FR_ADM_PLT_03_a_licensing_person_adds_a_module_from_next_month_a_second_person_approves_and_the_history_names_both()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = await CustomerAsync([], ct);
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var support = await h.PersonAsync(PlatformRoles.Support, ct);
        var nextMonth = DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime).AddDays(30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var change = new { modules = Hrm, limits = new Dictionary<string, long> { ["users.named"] = 40 }, maintenanceExpiresAt = nextMonth, effectiveFrom = nextMonth, reason = "customer bought HR" };

        // Only the licensing role drafts; a draft is the next version and shows the difference to what is in force.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes/preview", change, support.AccessToken, ct)).Status);
        var preview = await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes/preview", change, licensing.AccessToken, ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(2, preview.Json.GetProperty("payload").GetProperty("version").GetInt32());
        var differences = preview.Json.GetProperty("differences").EnumerateArray().ToDictionary(d => d.GetProperty("field").GetString()!, d => d.GetProperty("proposed").GetString());
        Assert.Equal("hrm", differences["modules"]);
        Assert.Contains("hrm.core", differences["features"], StringComparison.Ordinal);
        Assert.Equal("40", differences["limits.users.named"]);
        Assert.Equal(nextMonth, differences["term.maintenance_expires_at"]);
        Assert.Equal(nextMonth, differences["effective_from"]);

        // Refusals before anything is asked: an unknown module, a past date, no reason.
        Assert.Equal("errors.platform.entitlement_invalid", (await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes/preview", new { modules = Nope }, licensing.AccessToken, ct)).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes/preview", new { effectiveFrom = "2020-01-01" }, licensing.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes", new { modules = Hrm, effectiveFrom = nextMonth }, licensing.AccessToken, ct)).Status);

        var asked = await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes", change, licensing.AccessToken, ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("request");
        var id = request.GetProperty("id").GetGuid();
        Assert.Equal("pending", request.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes", change, licensing.AccessToken, ct)).Status); // one open change at a time
        Assert.Contains((await h.GetConsoleAsync($"/api/platform/requests?view=open&tenant={code}", support.AccessToken, ct)).Json.EnumerateArray(), r => r.GetProperty("id").GetGuid() == id);

        // The draft waits: the same person cannot approve it, nothing changed at the customer.
        var own = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, licensing.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        Assert.Equal("errors.platform.request_own", own.Json.GetProperty("title").GetString());
        Assert.Single(await Versions(code, support, ct));

        var approved = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { note = "contract 2026-114" }, admin.AccessToken, ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", approved.Json.GetProperty("status").GetString());
        Assert.Single(await Versions(code, support, ct)); // approved is not applied: the issuer's signature is still needed

        // The issuer's file must carry exactly the approved payload; a file for another payload or with another key is refused and the request stays approved.
        var approvedPayload = EntitlementPayload.FromJson((JsonNode.Parse(request.GetProperty("payload").GetRawText()) as JsonObject)!);
        var other = approvedPayload with { Claims = (JsonObject)approvedPayload.Claims.DeepClone() };
        other.Claims["limits"]!["users.named"] = 41;
        var mismatch = await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = fx.Sign(other) }, licensing.AccessToken, ct);
        Assert.Equal("errors.platform.entitlement_mismatch", mismatch.Json.GetProperty("title").GetString());
        using (var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var forged = await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = fx.Sign(approvedPayload, stranger) }, licensing.AccessToken, ct);
            Assert.Equal("errors.platform.entitlement_invalid", forged.Json.GetProperty("title").GetString());
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = fx.Sign(approvedPayload) }, support.AccessToken, ct)).Status);
        Assert.Equal("approved", (await h.GetConsoleAsync($"/api/platform/requests/{id}", support.AccessToken, ct)).Text("status"));
        var applied = await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = fx.Sign(approvedPayload) }, licensing.AccessToken, ct);
        Assert.True(applied.Status == HttpStatusCode.OK, applied.Body);
        Assert.Equal("applied", applied.Json.GetProperty("status").GetString());
        Assert.Equal(2, applied.Json.GetProperty("result").GetProperty("version").GetInt32());

        // The new version waits for its date (the customer keeps what it has until then); the history names who asked and who approved; the module is installed.
        var versions = await Versions(code, support, ct);
        Assert.Equal([2, 1], versions.Select(v => v.GetProperty("version").GetInt32()));
        Assert.Equal("scheduled", versions[0].GetProperty("status").GetString());
        Assert.Equal(licensing.Email, versions[0].GetProperty("requestedBy").GetString());
        Assert.Equal(admin.Email, versions[0].GetProperty("approvedBy").GetString());
        Assert.Equal(["hrm"], versions[0].GetProperty("modules").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(1, (await h.GetConsoleAsync($"/api/platform/customers/{code}", support.AccessToken, ct)).Json.GetProperty("entitlement").GetProperty("version").GetInt32());
        await using (var cp = await h.OpenControlPlaneAsync(ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenant_module_versions m join cp.tenant_databases d on d.id = m.tenant_database_id join cp.tenants t on t.id = d.tenant_id where t.code = $1 and m.module_id = 'hrm'", ct, code));
        }

        var audit = (await h.AuditOfAsync(licensing.Id, ct)).Select(a => a.Action).ToList();
        Assert.Contains("platform.entitlements.ask", audit);
        Assert.Contains("platform.request.apply", audit);
        Assert.Contains("platform.request.approve", (await h.AuditOfAsync(admin.Id, ct)).Select(a => a.Action));

        // An applied request is closed.
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = fx.Sign(approvedPayload) }, licensing.AccessToken, ct)).Status);
    }

    /// <summary>
    /// G31 (R-3469, lines A34 and A35): a whole licence change as an installation does it: the host on its two narrow logins, the approved text taken from the request as the page shows it, signed
    /// with the shipped <c>entitlement sign</c>, applied on the page. Before, the command added a licence number the approved text did not have, and every file was refused.
    /// </summary>
    [Fact]
    public async Task FR_ADM_PLT_03_FR_KRN_ENT_10_G31_a_whole_licence_change_with_the_shipped_signing_command()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = await CustomerAsync([], ct);
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var change = new { modules = Hrm, limits = new Dictionary<string, long> { ["users.named"] = 25 }, reason = "customer bought HR" };
        var preview = await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes/preview", change, licensing.AccessToken, ct);
        Assert.False(preview.Json.GetProperty("payload").TryGetProperty("licence_id", out _)); // nothing was asked for yet

        var asked = await h.PostConsoleAsync($"/api/platform/customers/{code}/entitlement-changes", change, licensing.AccessToken, ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var id = asked.Json.GetProperty("request").GetProperty("id").GetGuid();
        var approved = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, admin.AccessToken, ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        var shown = (await h.GetConsoleAsync($"/api/platform/requests/{id}", licensing.AccessToken, ct)).Json.GetProperty("payload");
        var number = shown.GetProperty("licence_id").GetGuid();
        var text = JsonSerializer.Serialize(shown, Indented);
        var signed = await SignAsync(text, ct);
        Assert.Equal(number, SignedEntitlement.Parse(signed).Payload.LicenceId);

        // Everything is compared, the number included: a file without it (the command gives it another one) and a file with one other limit are not what was approved.
        var without = (JsonObject)JsonNode.Parse(text)!;
        without.Remove("licence_id");
        var more = (JsonObject)JsonNode.Parse(text)!;
        more["claims"]!["limits"]!["users.named"] = 26;
        foreach (var other in new[] { without, more })
        {
            var refused = await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = await SignAsync(other.ToJsonString(), ct) }, licensing.AccessToken, ct);
            Assert.Equal("errors.platform.entitlement_mismatch", refused.Text("title"));
        }

        var applied = await h.PostConsoleAsync($"/api/platform/requests/{id}/apply", new { signedEntitlement = signed }, licensing.AccessToken, ct);
        Assert.True(applied.Status == HttpStatusCode.OK && applied.Text("status") == "applied", applied.Body);
        var versions = await Versions(code, licensing, ct);
        Assert.Equal([2, 1], versions.Select(v => v.GetProperty("version").GetInt32()));
        Assert.Equal("active", versions[0].GetProperty("status").GetString());
        await using var cp = await h.OpenControlPlaneAsync(ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1 and e.version = 2 and e.licence_id = $2", ct, code, number));
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The issuer's step with the shipped command: payload file in, signed file out.</summary>
    private async Task<string> SignAsync(string payload, CancellationToken ct)
    {
        var name = "g31-" + Guid.NewGuid().ToString("N")[..8];
        var (from, to) = (fx.TempFile(name + ".json"), fx.TempFile(name + ".signed.json"));
        await File.WriteAllTextAsync(from, payload, ct);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var exit = await Erp.Host.Migrator.OperatorCommands.RunAsync(
            ["entitlement", "sign", "--payload", from, "--key-id", fx.EntitlementKeyId, "--private-key", await fx.EntitlementPrivateKeyFileAsync(ct), "--out", to], output, errors, ct);
        Assert.True(exit == 0, errors.ToString());
        return await File.ReadAllTextAsync(to, ct);
    }

    /// <summary>
    /// G31 (line A34): the API host's login reads customers and changes none, not even for a lock; and still two people who ask for the same thing about one customer at the same moment make
    /// one request.
    /// </summary>
    [Fact]
    public async Task FR_KRN_TEN_09_G31_the_api_login_never_changes_a_customer_and_two_askers_at_once_make_one_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = await CustomerAsync([], ct);
        await using (var api = new Npgsql.NpgsqlConnection(fx.ApiControlPlane))
        {
            await api.OpenAsync(ct);
            foreach (var sql in new[] { "select id from cp.tenants where code = $1 for update", "update cp.tenants set legal_hold = true where code = $1", "delete from cp.tenants where code = $1" })
            {
                var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => TenancyFixture.ExecAsync(api, sql, ct, code));
                Assert.Equal(Npgsql.PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
            }

            Assert.Equal(0, await TenancyFixture.CountAsync(api, """
                select count(*) from (values ('cp.tenants'), ('cp.tenant_databases'), ('cp.tenant_domains'), ('cp.entitlements')) t(name), (values ('insert'), ('update'), ('delete')) p(name)
                where has_table_privilege(t.name, p.name) or (p.name <> 'delete' and has_any_column_privilege(t.name, p.name))
                """, ct));
        }

        var askers = new[] { await h.PersonAsync(PlatformRoles.Provisioning, ct), await h.PersonAsync(PlatformRoles.Provisioning, ct) };

        // Both wait behind the customer's lock, held here, and go on at the same moment.
        await using var cp = await h.OpenControlPlaneAsync(ct);
        await using var tx = await cp.BeginTransactionAsync(ct);
        await using (var find = new Npgsql.NpgsqlCommand("select id from cp.tenants where code = $1", cp, tx))
        {
            find.Parameters.Add(new Npgsql.NpgsqlParameter { Value = code });
            await Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformRequestStore.LockCustomerAsync(cp, tx, (Guid)(await find.ExecuteScalarAsync(ct))!, ct);
        }

        var asking = askers.Select(a => h.PostConsoleAsync($"/api/platform/customers/{code}/suspend-request", new { reason = "invoice unpaid" }, a.AccessToken, ct)).ToList();
        await using (var watch = await h.OpenControlPlaneAsync(ct))
        {
            while (await TenancyFixture.CountAsync(watch, "select count(*) from pg_locks l join pg_database d on d.oid = l.database where d.datname = current_database() and l.locktype = 'advisory' and not l.granted", ct) < 2)
            {
                Assert.DoesNotContain(asking, a => a.IsCompleted); // an answer while the lock is held: nobody waited for it
                await Task.Delay(20, ct);
            }
        }

        await tx.RollbackAsync(ct);
        var answers = await Task.WhenAll(asking);
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], answers.Select(a => a.Status).Order());
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_requests r join cp.tenants t on t.id = r.tenant_id where t.code = $1", ct, code));
    }

    private async Task<List<JsonElement>> Versions(string code, PlatformPerson person, CancellationToken ct) =>
        [.. (await h.GetConsoleAsync($"/api/platform/customers/{code}/entitlements", person.AccessToken, ct)).Json.EnumerateArray()];

    [Fact]
    public async Task FR_ADM_PLT_11_suspend_and_resume_are_asked_by_provisioning_and_approved_by_a_platform_admin()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = await CustomerAsync(["hrm"], ct);
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var support = await h.PersonAsync(PlatformRoles.Support, ct);

        Assert.Equal(HttpStatusCode.NotFound, (await h.PostConsoleAsync("/api/platform/customers/nobody/suspend-request", new { reason = "unknown" }, provisioning.AccessToken, ct)).Status);

        // A support person cannot suspend; a reason is needed; resume of an active customer is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/customers/{code}/suspend-request", new { reason = "unpaid" }, support.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync($"/api/platform/customers/{code}/suspend-request", new { }, provisioning.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync($"/api/platform/customers/{code}/resume-request", new { reason = "paid" }, provisioning.AccessToken, ct)).Status);

        var asked = await h.PostConsoleAsync($"/api/platform/customers/{code}/suspend-request", new { reason = "invoice 1042 unpaid for 60 days" }, provisioning.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Created, asked.Status);
        var id = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync($"/api/platform/customers/{code}/suspend-request", new { reason = "again" }, provisioning.AccessToken, ct)).Status);
        Assert.Equal("active", await StatusAsync(code, ct));

        // The person who asked has no approval right; a person without it is refused; a platform admin approves and the customer is suspended.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, provisioning.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, support.AccessToken, ct)).Status);
        var approved = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { note = "agreed with finance" }, admin.AccessToken, ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("applied", approved.Json.GetProperty("status").GetString());
        Assert.Equal("suspended", await StatusAsync(code, ct));
        Assert.Equal("suspended", (await h.GetConsoleAsync($"/api/platform/customers?q={code}", support.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code).GetProperty("status").GetString());

        // Resume works the same way, and both actions are in the platform audit with the reason.
        var resume = await h.PostConsoleAsync($"/api/platform/customers/{code}/resume-request", new { reason = "invoice paid" }, provisioning.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Created, resume.Status);
        Assert.Equal("applied", (await h.PostConsoleAsync($"/api/platform/requests/{resume.Json.GetProperty("id").GetGuid()}/approve", new { }, admin.AccessToken, ct)).Text("status"));
        Assert.Equal("active", await StatusAsync(code, ct));
        var audit = await h.GetConsoleAsync($"/api/platform/audit?tenant={code}&limit=100", admin.AccessToken, ct);
        var actions = audit.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("action").GetString()).ToList();
        Assert.Contains("tenant.suspend", actions);
        Assert.Contains("tenant.resume", actions);
        Assert.Contains("platform.request.ask.tenant_suspend", actions);
    }

    private async Task<string> StatusAsync(string code, CancellationToken ct)
    {
        await using var cp = await h.OpenControlPlaneAsync(ct);
        await using var command = new Npgsql.NpgsqlCommand("select status from cp.tenants where code = $1", cp);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = code });
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }
}
