using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// The customer list of the vendor console (slice S1.17b Build item 6; FR-ADM-PLT-01; ruling Q10): columns, filters, sorting and paging, saved views,
/// the CSV export recorded in the platform audit, and the detail page. The console reads the control plane only.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformCustomerTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    [Fact]
    public async Task FR_ADM_PLT_01_the_list_shows_every_customer_with_its_columns_and_filters_sorts_and_pages()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        var all = await h.GetConsoleAsync("/api/platform/customers?limit=200", person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, all.Status);
        var rows = all.Json.GetProperty("rows").EnumerateArray().ToList();
        Assert.True(all.Json.GetProperty("total").GetInt32() >= 2);
        var a = rows.Single(r => r.GetProperty("code").GetString() == fx.CodeA);
        Assert.Equal("active", a.GetProperty("status").GetString());
        Assert.Equal("pk-1", a.GetProperty("region").GetString());
        Assert.Equal(fx.ClusterName, a.GetProperty("cluster").GetString());
        Assert.Equal("business", a.GetProperty("edition").GetString());
        Assert.Contains("hrm", a.GetProperty("modules").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("active", a.GetProperty("licenceState").GetString());
        Assert.False(string.IsNullOrEmpty(a.GetProperty("version").GetString()));
        Assert.Contains(a.GetProperty("health").GetString(), CustomerHealth.All);

        // Search on code or name, equality filters, sort and paging.
        // Other tests of the fixture's database add customers whose codes contain these codes, so a search finds the customer among others, never alone.
        var found = (await h.GetConsoleAsync($"/api/platform/customers?q={fx.CodeA.ToUpperInvariant()}", person.AccessToken, ct)).Json.GetProperty("rows");
        Assert.Contains(found.EnumerateArray(), r => r.GetProperty("code").GetString() == fx.CodeA);
        Assert.All(found.EnumerateArray(), r => Assert.Contains(fx.CodeA, r.GetProperty("code").GetString() + r.GetProperty("name").GetString()!.ToLowerInvariant(), StringComparison.Ordinal));
        Assert.Equal(0, (await h.GetConsoleAsync("/api/platform/customers?status=suspended&q=" + fx.CodeA, person.AccessToken, ct)).Json.GetProperty("total").GetInt32());
        Assert.Contains((await h.GetConsoleAsync($"/api/platform/customers?module=hrm&cluster={fx.ClusterName}&edition=business&q={fx.CodeB}", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray(), r => r.GetProperty("code").GetString() == fx.CodeB);
        var byCode = (await h.GetConsoleAsync("/api/platform/customers?sort=code&limit=200", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("code").GetString()).ToList();
        var descending = (await h.GetConsoleAsync("/api/platform/customers?sort=code&desc=true&limit=200", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("code").GetString()).ToList();
        Assert.Equal(byCode.Order(StringComparer.Ordinal), byCode);
        Assert.Equal(byCode.AsEnumerable().Reverse(), descending);
        var page = (await h.GetConsoleAsync("/api/platform/customers?limit=1&offset=1&sort=code", person.AccessToken, ct)).Json;
        Assert.Equal(byCode[1], Assert.Single(page.GetProperty("rows").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(byCode.Count, page.GetProperty("total").GetInt32());

        // Unauthenticated and customer tokens never reach it.
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/customers", null, ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/customers", fx.Token(fx.CodeA), ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_01_the_licence_state_follows_the_end_date_and_health_follows_the_backup()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        var today = DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime);
        await using var cp = await h.OpenControlPlaneAsync(ct);

        // Test shortcuts on the control plane: an end date ten days away is "warning" (30 warning days), long past is "locked"; a fresh backup is "healthy".
        try
        {
            await TenancyFixture.ExecAsync(cp, "update cp.entitlements e set expires_at = $2 from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')", ct, fx.CodeB, today.AddDays(10));
            await fx.ResignAsync(fx.CodeB, ct); // S1.74a2 review M1: a row changed by SQL is signed again, as the vendor's file would be
            Assert.Equal("warning", (await Row(person, fx.CodeB, ct)).GetProperty("licenceState").GetString());
            Assert.Equal("attention", (await Row(person, fx.CodeB, ct)).GetProperty("health").GetString());
            await TenancyFixture.ExecAsync(cp, "update cp.entitlements e set expires_at = $2 from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')", ct, fx.CodeB, today.AddDays(-400));
            await fx.ResignAsync(fx.CodeB, ct);
            var locked = await Row(person, fx.CodeB, ct);
            Assert.Equal("locked", locked.GetProperty("licenceState").GetString());
            Assert.Equal("critical", locked.GetProperty("health").GetString());
            Assert.Contains((await h.GetConsoleAsync($"/api/platform/customers?licence=locked&q={fx.CodeB}", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray(), r => r.GetProperty("code").GetString() == fx.CodeB);
            await TenancyFixture.ExecAsync(cp, "update cp.entitlements e set expires_at = null from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')", ct, fx.CodeB);
            await fx.ResignAsync(fx.CodeB, ct);
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases d set last_backup_at = $2 from cp.tenants t where t.id = d.tenant_id and t.code = $1", ct, fx.CodeB, h.Clock.UtcNow);
            Assert.Equal("healthy", (await Row(person, fx.CodeB, ct)).GetProperty("health").GetString());
            h.Clock.Advance(TimeSpan.FromDays(4));
            await h.SignInAsync(person, ct); // the console session ended meanwhile (8 hours)
            Assert.Equal("attention", (await Row(person, fx.CodeB, ct)).GetProperty("health").GetString()); // the backup is older than three days
        }
        finally
        {
            await TenancyFixture.ExecAsync(cp, "update cp.entitlements e set expires_at = null from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')", ct, fx.CodeB);
            await fx.ResignAsync(fx.CodeB, ct);
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases d set last_backup_at = null from cp.tenants t where t.id = d.tenant_id and t.code = $1", ct, fx.CodeB);
        }
    }

    private async Task<JsonElement> Row(PlatformPerson person, string code, CancellationToken ct) =>
        (await h.GetConsoleAsync($"/api/platform/customers?q={code}", person.AccessToken, ct)).Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code);

    [Fact]
    public async Task FR_ADM_PLT_01_saved_views_belong_to_the_person_and_the_export_is_csv_with_formulas_made_safe_and_in_the_audit()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        var other = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        var saved = await h.PostConsoleAsync("/api/platform/customer-views", new { name = "Business on the cluster", filters = new { edition = "business", cluster = fx.ClusterName } }, person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        var again = await h.PostConsoleAsync("/api/platform/customer-views", new { name = "Business on the cluster", filters = new { edition = "business" } }, person.AccessToken, ct);
        Assert.Equal(saved.Json.GetProperty("id").GetGuid(), again.Json.GetProperty("id").GetGuid()); // same name replaces
        var mine = (await h.GetConsoleAsync("/api/platform/customer-views", person.AccessToken, ct)).Json.EnumerateArray().ToList();
        Assert.Equal("business", Assert.Single(mine).GetProperty("filters").GetProperty("edition").GetString());
        Assert.Empty((await h.GetConsoleAsync("/api/platform/customer-views", other.AccessToken, ct)).Json.EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync("/api/platform/customer-views", new { name = "", filters = new { } }, person.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsyncDelete($"/api/platform/customer-views/{saved.Json.GetProperty("id").GetGuid()}", other.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsyncDelete($"/api/platform/customer-views/{saved.Json.GetProperty("id").GetGuid()}", person.AccessToken, ct)).Status);

        // The export: the shown columns, the filter applied, a watermark, formulas neutralised; recorded in the audit.
        await using (var cp = await h.OpenControlPlaneAsync(ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.tenants set name = '=HYPERLINK(\"x\")' where code = $1", ct, fx.CodeB);
        }

        try
        {
            var csv = await h.GetConsoleAsync($"/api/platform/customers/export?q={fx.CodeB}", person.AccessToken, ct);
            Assert.Equal(HttpStatusCode.OK, csv.Status);
            var lines = csv.Body.TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains(person.Email, lines[0], StringComparison.Ordinal);
            Assert.Equal("code,name,status,region,cluster,edition,modules,users,storage_bytes,licence_state,version,last_activity,health", lines[1]);
            Assert.StartsWith(fx.CodeB + ",\"'=HYPERLINK(\"\"x\"\")\",active,", lines.Single(l => l.StartsWith(fx.CodeB + ",", StringComparison.Ordinal)), StringComparison.Ordinal);
            Assert.All(lines.Skip(2), l => Assert.Contains(fx.CodeB, l, StringComparison.Ordinal)); // only the filtered customers
            Assert.Contains(await h.AuditOfAsync(person.Id, ct), a => a is ("platform.customers.export", "success", _, _));
        }
        finally
        {
            await using var cp = await h.OpenControlPlaneAsync(ct);
            await TenancyFixture.ExecAsync(cp, "update cp.tenants set name = $2 where code = $1", ct, fx.CodeB, "Customer " + fx.CodeB.ToUpperInvariant());
        }
    }

    [Fact]
    public async Task FR_ADM_PLT_01_the_detail_page_shows_domains_entitlement_and_usage_and_never_business_data()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        var detail = await h.GetConsoleAsync($"/api/platform/customers/{fx.CodeA}", person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.Equal([TenancyFixture.HostOf(fx.CodeA)], detail.Json.GetProperty("domains").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal("business", detail.Json.GetProperty("entitlement").GetProperty("edition").GetString());
        Assert.Equal("sme", detail.Json.GetProperty("sizeProfile").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetConsoleAsync("/api/platform/customers/nobody", person.AccessToken, ct)).Status);
        var history = (await h.GetConsoleAsync($"/api/platform/customers/{fx.CodeA}/entitlements", person.AccessToken, ct)).Json.EnumerateArray().ToList();
        Assert.Equal(1, history[0].GetProperty("version").GetInt32());
        Assert.Contains(await h.AuditOfAsync(person.Id, ct), a => a is ("platform.customers.view", "success", _, _));
    }

    [Fact]
    public async Task FR_ADM_PLT_04_the_console_lists_issued_licences_with_revocation_and_never_a_key_or_signature()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        var all = await h.GetConsoleAsync($"/api/platform/licences?customer={fx.CodeA}", person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, all.Status);
        var rows = all.Json.EnumerateArray().ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(fx.CodeA, r.GetProperty("customer").GetString()));
        Assert.Equal("saas", rows[0].GetProperty("deployment").GetString());
        Assert.False(rows[0].GetProperty("revoked").GetBoolean());
        Assert.DoesNotContain("signature", all.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PRIVATE", all.Body, StringComparison.Ordinal);

        // A status filter and an unknown customer.
        Assert.Empty((await h.GetConsoleAsync($"/api/platform/licences?customer={fx.CodeA}&status=locked", person.AccessToken, ct)).Json.EnumerateArray());
        Assert.Empty((await h.GetConsoleAsync("/api/platform/licences?customer=nobody", person.AccessToken, ct)).Json.EnumerateArray());

        // A revoked licence is shown as revoked with its reason (a customer row of its own: no shared customer is revoked).
        var code = "lic" + Guid.NewGuid().ToString("N")[..8];
        var licenceId = Guid.CreateVersion7();
        await using (var cp = await fx.OpenControlPlaneAsync(ct))
        {
            var now = DateTimeOffset.UtcNow;
            var tenant = Guid.CreateVersion7(now);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.tenants (id, code, name, region_code, deployment_type, country_code, size_profile, legal_hold, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'Licence list customer', 'pk-1', 'on_prem', 'PK', 'sme', false, 'active', $3, $4, $3, $4, 1)
                """, ct, tenant, code, now, fx.Admin.Id);
            var claims = TenancyFixture.Claims(["hrm"]);
            claims["deployment"] = "on_prem";
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.entitlements (id, tenant_id, version, edition, claims, signature, signing_key_id, effective_from, expires_at, state_since, status, created_at, created_by, updated_at, updated_by, row_version, licence_id)
                values ($1, $2, 1, 'business', $3::jsonb, $4, $5, $6, null, $7, 'active', $7, $8, $7, $8, 1, $9)
                """, ct, Guid.CreateVersion7(now), tenant, claims.ToJsonString(), new byte[] { 1 }, fx.EntitlementKeyId, new DateOnly(2026, 11, 1), now, fx.Admin.Id, licenceId);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.licence_revocations (id, licence_id, tenant_code, reason, revoked_at, source, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, 'test', $4, 'issuer', $4, $5, $4, $5, 1)
                """, ct, Guid.CreateVersion7(now), licenceId, code, now, fx.Admin.Id);
        }

        var revoked = (await h.GetConsoleAsync($"/api/platform/licences?customer={code}", person.AccessToken, ct)).Json.EnumerateArray().Single();
        Assert.True(revoked.GetProperty("revoked").GetBoolean());
        Assert.Equal("test", revoked.GetProperty("revokedReason").GetString());
        Assert.Equal(("on_prem", licenceId.ToString()), (revoked.GetProperty("deployment").GetString(), revoked.GetProperty("licenceId").GetString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/licences", null, ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_08_the_report_measures_a_customer_and_the_console_shows_capacity_slow_tenants_alerts_and_move_candidates()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        var refreshed = await h.PostConsoleAsync($"/api/platform/capacity/refresh?customer={fx.CodeA}", null, person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, refreshed.Status);
        var outcome = refreshed.Json.EnumerateArray().Single();
        Assert.True(outcome.GetProperty("ok").GetBoolean(), refreshed.Body);

        // A queued run that is old counts as a backlog; a failed one counts as a failure.
        await using (var owner = await fx.OpenTenantAsync(fx.CodeA, "owner", ct))
        {
            var now = DateTimeOffset.UtcNow;
            await TenancyFixture.ExecAsync(owner, "insert into job.runs (id, definition_id, status, priority, attempt, created_at, created_by, updated_at, updated_by, row_version) select $1, (select id from job.definitions limit 1), 'queued', 0, 0, $2, $3, $2, $3, 1",
                ct, Guid.CreateVersion7(now), now.AddHours(-2), Guid.Empty);
            await TenancyFixture.ExecAsync(owner, "insert into job.runs (id, definition_id, status, priority, attempt, finished_at, created_at, created_by, updated_at, updated_by, row_version) select $1, (select id from job.definitions limit 1), 'failed', 0, 1, $2, $2, $3, $2, $3, 1",
                ct, Guid.CreateVersion7(now), now.AddMinutes(-5), Guid.Empty);
        }

        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/capacity/refresh?customer={fx.CodeA}", null, person.AccessToken, ct)).Status);
        var view = await h.GetConsoleAsync("/api/platform/capacity?slowMinutes=30&top=500", person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, view.Status);
        var cluster = view.Json.GetProperty("clusters").EnumerateArray().Single(c => c.GetProperty("name").GetString() == fx.ClusterName);
        Assert.True(cluster.GetProperty("sizeBytes").GetInt64() > 0);
        Assert.True(cluster.GetProperty("jobsQueued").GetInt32() >= 1);
        var slow = view.Json.GetProperty("slow").EnumerateArray().Single(r => r.GetProperty("customer").GetString() == fx.CodeA);
        Assert.True(slow.GetProperty("oldestQueuedMinutes").GetInt32() >= 110);
        Assert.True(slow.GetProperty("jobsFailed24h").GetInt32() >= 1);
        Assert.Contains(view.Json.GetProperty("largest").EnumerateArray(), r => r.GetProperty("customer").GetString() == fx.CodeA);
        Assert.Contains(view.Json.GetProperty("alerts").EnumerateArray(), a => a.GetProperty("code").GetString() == "queue_backlog" && a.GetProperty("subject").GetString() == fx.CodeA);
        Assert.Contains(view.Json.GetProperty("alerts").EnumerateArray(), a => a.GetProperty("code").GetString() == "jobs_failed" && a.GetProperty("subject").GetString() == fx.CodeA);
        Assert.DoesNotContain("password", view.Body, StringComparison.OrdinalIgnoreCase);

        // A cluster that is draining lists its customers as move candidates (planning only: nothing moves).
        await using (var cp = await fx.OpenControlPlaneAsync(ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set status = 'draining' where name = $1", ct, fx.ClusterName);
        }

        try
        {
            var draining = await h.GetConsoleAsync("/api/platform/capacity?top=500", person.AccessToken, ct);
            Assert.Contains(draining.Json.GetProperty("moveCandidates").EnumerateArray(), m => m.GetProperty("customer").GetString() == fx.CodeA && m.GetProperty("reason").GetString() == "cluster_draining");
        }
        finally
        {
            await using var cp = await fx.OpenControlPlaneAsync(ct);
            await TenancyFixture.ExecAsync(cp, "update cp.db_clusters set status = 'active' where name = $1", ct, fx.ClusterName);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/capacity", null, ct)).Status);
    }
}
