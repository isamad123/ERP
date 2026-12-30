using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PortableExports;

/// <summary>The customer's own side of their leaving (slice G19, R-3374): while everybody is locked out, their administrator makes the copy, downloads it and says that it was received, or that none is wanted.</summary>
public sealed partial class PortableExportTests
{
    /// <summary>What an approved closing leaves in the vendor's registry (the approval itself is tested in <c>OffboardingTests</c>), and a deletion that somebody already asked for.</summary>
    private async Task CloseAsync()
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, """
            with t as (update cp.tenants set status = 'offboarding' where code = $1 returning id),
                 r as (insert into cp.platform_requests (id, kind, tenant_id, payload, reason, status, requested_by, requested_at, expires_at, created_at, created_by, updated_at, updated_by)
                       select gen_random_uuid(), k.kind, t.id, '{}', 'leaving', k.status, u.id, $2, $2 + interval '7 days', $2, u.id, $2, u.id
                       from t, (select id from cp.platform_users order by created_at limit 1) u, (values ('tenant_close', 'applied'), ('tenant_delete', 'pending')) k(kind, status) returning id, kind, tenant_id, requested_by)
            insert into cp.tenant_offboardings (id, tenant_id, close_request_id, status, status_before, closed_at, reason, contact_name, contact_email, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), tenant_id, id, 'closed', 'active', $2, 'leaving', 'Amina Shah', 'amina@customer.test', $2, requested_by, $2, requested_by from r where kind = 'tenant_close'
            """, Ct, _rig.Code, _rig.Docs.Clock.UtcNow);
    }

    private async Task<string> RegistryAsync(string what)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        return await TenancyFixture.ScalarTextAsync(cp, $"select coalesce(({what})::text, '') from cp.tenant_offboardings o join cp.tenants t on t.id = o.tenant_id where t.code = $1 order by o.closed_at desc limit 1", Ct, _rig.Code) ?? string.Empty;
    }

    /// <summary>Asked, approved by a second person at the copy's own address and made by the worker; answers the copy and its parts, not yet downloaded.</summary>
    private async Task<(Guid Id, List<int> Parts)> MadeAsync()
    {
        var (request, checker) = await AskAsync();
        var approved = await _rig.PostJsonAsync($"{Base}/approvals/{request}/approve", new { reason = "agreed" }, Ct, checker);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        var id = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single(r => r.GetProperty("status").GetString() == "approved").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await _rig.PostJsonAsync($"{Base}/{id}/start", null, Ct)).Status);
        await _rig.RunJobsAsync(Ct);
        var row = (await _rig.GetAsync($"{Base}/{id}", Ct)).Json;
        Assert.True(row.GetProperty("status").GetString() == "done", row.ToString());
        return (id, [.. row.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("number").GetInt32())]);
    }

    private async Task DownloadAsync(Guid id, IEnumerable<int> parts)
    {
        foreach (var part in parts)
        {
            Assert.Equal(HttpStatusCode.OK, (await _rig.GetAsync($"{Base}/{id}/parts/{part}", Ct)).Status);
        }
    }

    [Fact]
    public async Task G19_R_3374_FR_ADM_PLT_11_a_closed_customer_makes_the_copy_and_only_a_copy_made_and_downloaded_after_the_closing_counts_as_received()
    {
        var (early, earlyParts) = await MadeAsync();
        await DownloadAsync(early, earlyParts);
        var open = (await _rig.GetAsync($"{Base}/closing", Ct)).Json;
        Assert.False(open.GetProperty("closed").GetBoolean());
        Assert.Equal((HttpStatusCode.Conflict, "errors.portable_export.not_closed"), Refusal(await _rig.PostJsonAsync($"{Base}/{early}/received", new { leftOutRead = true }, Ct)));

        _rig.Docs.Clock.Advance(TimeSpan.FromMinutes(5));
        await CloseAsync();
        var locked = await _rig.GetAsync("/api/org/companies", Ct);
        Assert.True(locked.Status == HttpStatusCode.Forbidden, locked.Text); // nobody works any more, the exit stays open
        var closing = (await _rig.GetAsync($"{Base}/closing", Ct)).Json;
        Assert.Equal((true, true, JsonValueKind.Null, 0), (closing.GetProperty("closed").GetBoolean(), closing.GetProperty("canState").GetBoolean(), closing.GetProperty("state").ValueKind, closing.GetProperty("receivable").GetArrayLength()));
        Assert.Equal((HttpStatusCode.Conflict, "errors.portable_export.not_received"), Refusal(await _rig.PostJsonAsync($"{Base}/{early}/received", new { leftOutRead = true }, Ct))); // from before the closing

        _rig.Docs.Clock.Advance(TimeSpan.FromMinutes(5));
        var (copy, parts) = await MadeAsync(); // the worker makes it although the customer is closed
        Assert.Equal((HttpStatusCode.Conflict, "errors.portable_export.not_received"), Refusal(await _rig.PostJsonAsync($"{Base}/{copy}/received", new { leftOutRead = true }, Ct))); // made, not downloaded
        await DownloadAsync(copy, parts);
        Assert.Equal([copy], (await _rig.GetAsync($"{Base}/closing", Ct)).Json.GetProperty("receivable").EnumerateArray().Select(r => r.GetGuid()));
        Assert.Equal((HttpStatusCode.Conflict, "errors.portable_export.read_left_out"), Refusal(await _rig.PostJsonAsync($"{Base}/{copy}/received", new { leftOutRead = false }, Ct)));
        Assert.Equal(string.Empty, await RegistryAsync("o.copy_state"));

        var said = await _rig.PostJsonAsync($"{Base}/{copy}/received", new { leftOutRead = true }, Ct);
        Assert.True(said.Status == HttpStatusCode.OK && said.Json.GetProperty("state").GetString() == "received", said.Text);
        Assert.Equal($"received customer {copy}", await RegistryAsync("o.copy_state || ' ' || o.copy_stated_via || ' ' || o.copy_export_id"));
        Assert.Equal(await _rig.ScalarAsync<string>("select manifest_sha256 from itg.portable_exports where id = $1", Ct, copy), await RegistryAsync("o.copy_manifest_sha256"));
        Assert.Equal("withdrawn", await RegistryAsync("(select r.status from cp.platform_requests r where r.tenant_id = t.id and r.kind = 'tenant_delete')")); // asked for on the word of before
        Assert.Equal(1L, await _rig.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'itg.portable_export.received' and details ->> 'export_id' = $1", Ct, copy.ToString()));
    }

    [Fact]
    public async Task G19_R_3374_a_customer_says_that_no_copy_is_wanted_with_the_reason_and_only_who_may_copy_everything_says_it()
    {
        await CloseAsync();
        var stranger = await PersonAsync("org.companies.read");
        foreach (var refused in new[] { await _rig.GetAsync($"{Base}/closing", Ct, stranger), await _rig.PostJsonAsync($"{Base}/declined", new { reason = "we have our own" }, Ct, stranger) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        }

        Assert.Equal((HttpStatusCode.BadRequest, "errors.portable_export.reason_required"), Refusal(await _rig.PostJsonAsync($"{Base}/declined", new { reason = "no" }, Ct)));
        var said = await _rig.PostJsonAsync($"{Base}/declined", new { reason = "We have our own files" }, Ct);
        Assert.True(said.Status == HttpStatusCode.OK && said.Json.GetProperty("state").GetString() == "declined", said.Text);
        Assert.Equal("declined customer We have our own files", await RegistryAsync("o.copy_state || ' ' || o.copy_stated_via || ' ' || o.copy_statement"));

        // Once the deletion began nothing is said any more.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                update cp.tenant_offboardings o set status = 'deleting', delete_request_id = o.close_request_id, deletion_started_at = now(), deletion_started_by = o.created_by
                from cp.tenants t where t.id = o.tenant_id and t.code = $1
                """, Ct, _rig.Code);
        }

        Assert.Equal((HttpStatusCode.Conflict, "errors.portable_export.not_closed"), Refusal(await _rig.PostJsonAsync($"{Base}/declined", new { reason = "changed our mind" }, Ct)));
        Assert.False((await _rig.GetAsync($"{Base}/closing", Ct)).Json.GetProperty("canState").GetBoolean());
    }

    /// <summary>R-3724: the copy holds what its maker may read, and the pages for users and approvals of a closed customer do not open; so the roles it needs are given and approved at the copy's own address.</summary>
    [Fact]
    public async Task G19_R_3724_the_administrators_of_a_closed_customer_still_give_and_approve_the_role_the_copy_needs_and_nothing_else()
    {
        Assert.Equal((HttpStatusCode.Conflict, "errors.portable_export.not_closed"), Refusal(await _rig.GetAsync($"{Base}/rights", Ct)));
        var second = await _rig.Docs.UserAsync(Ct, "tenant_admin");
        var maker = await _rig.Docs.UserAsync(Ct, "tenant_admin");
        var only = await PersonAsync("itg.portable_exports.manage");
        var hr = await _rig.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct);
        var name = await _rig.ScalarAsync<string>("select username from iam.users where id = $1", Ct, maker);
        var other = (await _rig.PostJsonAsync(Base, new { reason = "leaving" }, Ct)).Json.GetProperty("requestId").GetGuid(); // another held change, from before
        await CloseAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.PostJsonAsync("/api/iam/user-roles", new { userId = maker, roleId = hr, reason = "copy" }, Ct)).Status); // the ordinary page is closed

        var rights = (await _rig.GetAsync($"{Base}/rights", Ct)).Json;
        Assert.True(rights.GetProperty("mayGive").GetBoolean());
        Assert.Contains(hr, rights.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()));
        var stranger = (await _rig.GetAsync($"{Base}/rights", Ct, only)).Json;
        Assert.Equal((false, 0), (stranger.GetProperty("mayGive").GetBoolean(), stranger.GetProperty("roles").GetArrayLength()));
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.PostJsonAsync($"{Base}/rights", new { user = name, roleId = hr, reason = "for the copy" }, Ct, only)).Status);
        Assert.InRange((int)(await _rig.PostJsonAsync($"{Base}/rights", new { user = "nobody-" + name, roleId = hr, reason = "for the copy" }, Ct)).Status, 400, 404);

        var given = await _rig.PostJsonAsync($"{Base}/rights", new { user = name.ToUpperInvariant(), roleId = hr, reason = "for the copy" }, Ct);
        Assert.True(given.Status == HttpStatusCode.Accepted, given.Text); // a role with sensitive rights waits for a second person
        var seen = System.Text.Json.Nodes.JsonNode.Parse((await _rig.GetAsync($"{Base}/rights", Ct, second)).Text)!;
        var waiting = Assert.Single(JsonSerializer.SerializeToElement(seen["waiting"]).EnumerateArray());
        seen["roles"] = new System.Text.Json.Nodes.JsonArray(seen["roles"]!.AsArray().Single(r => (Guid)r!["id"]! == hr)!.DeepClone()); // one role stands for the shipped ones
        Web.WebAnswers.Same("copy-rights", JsonSerializer.SerializeToElement(seen));
        var request = waiting.GetProperty("requestId").GetGuid();
        Assert.Equal((false, true, "for the copy"), (waiting.GetProperty("mine").GetBoolean(), waiting.GetProperty("canApprove").GetBoolean(), waiting.GetProperty("reason").GetString()));
        Assert.True(Assert.Single((await _rig.GetAsync($"{Base}/rights", Ct)).Json.GetProperty("waiting").EnumerateArray()).GetProperty("mine").GetBoolean());
        Assert.NotEqual(HttpStatusCode.OK, (await _rig.PostJsonAsync($"{Base}/rights/{request}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.PostJsonAsync($"{Base}/rights/{other}/approve", new { reason = "agreed" }, Ct, second)).Status); // only roles are approved here
        Assert.NotEqual(HttpStatusCode.OK, (await _rig.PostJsonAsync($"{Base}/rights/{request}/approve", new { reason = "for me" }, Ct, maker)).Status); // who gets it does not approve it either: three people
        const string held = "select count(*) from iam.user_roles where user_id = $1 and role_id = $2 and company_id is null";
        Assert.Equal(0L, await _rig.ScalarAsync<long>(held, Ct, maker, hr));
        var approved = await _rig.PostJsonAsync($"{Base}/rights/{request}/approve", new { reason = "agreed" }, Ct, second);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        Assert.Equal(1L, await _rig.ScalarAsync<long>(held, Ct, maker, hr));
    }

    private static (HttpStatusCode Status, string? Title) Refusal(Documents.FileAnswer answer) => (answer.Status, answer.Json.GetProperty("title").GetString());
}
