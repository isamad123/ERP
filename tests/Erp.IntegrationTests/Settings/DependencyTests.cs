using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Settings;

/// <summary>What uses an object before it is changed or retired (slice S1.74d2; FR-ADM-NAV-06, R-2192): uses in force are found in the kernel and in HR, ended ones are not, and a name the person may not read is only counted.</summary>
[Collection(TenancyGroup.Name)]
public sealed class DependencyTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] North = ["north"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Unique => Guid.NewGuid().ToString("N")[..8];

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Dictionary<string, (long Count, string[] Names)>> UsesAsync(Guid user, string path)
    {
        var answer = await _h.GetAsync(user, path + "/uses", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, path + ": " + answer.Body);
        return answer.Json.EnumerateArray().ToDictionary(u => u.GetProperty("usedBy").GetString()!,
            u => (u.GetProperty("count").GetInt64(), u.GetProperty("names").EnumerateArray().Select(n => n.GetProperty("en").GetString()!).ToArray()));
    }

    [Fact]
    public async Task FR_ADM_NAV_06_a_role_shows_the_people_groups_routes_rules_and_checklists_that_use_it_and_not_what_has_ended()
    {
        var (admin, system) = (await _h.UserAsync(Ct, null, "tenant_admin"), BaselineSeed.SystemUserId);
        var role = await _h.RoleAsync(Ct, ["org.org_units.read"]);
        var code = await _h.ScalarAsync<string>("select code from iam.roles where id = $1", Ct, role);
        Assert.Empty(await UsesAsync(admin, $"/api/iam/roles/{role}"));

        await _h.AssignAsync(await _h.UserAsync(Ct), role, null, _h.Today, null, Ct);
        var (group, ended) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var (id, name, until) in new[] { (group, "Night team", (DateOnly?)null), (ended, "Old team", new DateOnly(2020, 2, 1)) })
        {
            await _h.ExecAsync("insert into iam.user_groups (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values ($1, $2, jsonb_build_object('en', $3::text), now(), $4, now(), $4)", Ct, id, "g" + Unique, name, system);
            await _h.ExecAsync("""
                insert into iam.user_group_roles (id, group_id, role_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 'test', '2020-01-01', $4, now(), $5, now(), $5)
                """, Ct, Guid.CreateVersion7(), id, role, until, system);
        }

        await _h.ExecAsync("""
            insert into ntf.subscriptions (id, event_code, audience, channels, is_mandatory, name, created_at, created_by, updated_at, updated_by)
            select $1, event_code, jsonb_build_object('roles', jsonb_build_array(lower($2::text)), 'groups', jsonb_build_array($3::text)), array['in_app'], false, 'Tell the night team', now(), $4, now(), $4
            from (values ('kernel.test')) e(event_code)
            """, Ct, Guid.CreateVersion7(), code, group.ToString(), system);
        var definition = await _h.ScalarAsync<Guid>("select id from wf.workflow_definitions order by code limit 1", Ct);
        var routeName = await _h.ScalarAsync<string>("select name_i18n ->> 'en' from wf.workflow_definitions where id = $1", Ct, definition);
        var draft = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into wf.workflow_versions (id, definition_id, version, status, definition, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 9001, 'retired', jsonb_build_object('steps', jsonb_build_array(jsonb_build_object('key', 'a', 'approver', jsonb_build_object('kind', 'role', 'role', $3::text)))), now(), $4, now(), $4)
            """, Ct, draft, definition, code, system);
        try
        {
            var before = await UsesAsync(admin, $"/api/iam/roles/{role}");
            Assert.False(before.ContainsKey("approval_route")); // a retired version is history
            await _h.ExecAsync("update wf.workflow_versions set status = 'draft' where id = $1", Ct, draft);
            var uses = await UsesAsync(admin, $"/api/iam/roles/{role}");
            Assert.Equal((1L, 0), (uses["person"].Count, uses["person"].Names.Length));
            Assert.Equal(["Night team"], uses["user_group"].Names);
            Assert.Equal(["Tell the night team"], uses["notification_rule"].Names);
            Assert.Equal([routeName], uses["approval_route"].Names);
            Assert.Equal(["Tell the night team"], (await UsesAsync(admin, $"/api/iam/user-groups/{group}"))["notification_rule"].Names);

            // Someone who may read roles, and neither rules nor routes, learns that they exist and not their names.
            var reader = await _h.UserAsync(Ct);
            await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["iam.roles.read"]), null, _h.Today, null, Ct);
            var counted = await UsesAsync(reader, $"/api/iam/roles/{role}");
            Assert.Equal((1L, 0), (counted["approval_route"].Count, counted["approval_route"].Names.Length));
            Assert.Equal((1L, 0), (counted["notification_rule"].Count, counted["notification_rule"].Names.Length));
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(reader, $"/api/iam/user-groups/{group}/uses", Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(reader, $"/api/iam/roles/{Guid.CreateVersion7()}/uses", Ct)).Status);
        }
        finally
        {
            await _h.ExecAsync("delete from wf.workflow_versions where id = $1", Ct, draft);
        }
    }

    [Fact]
    public async Task FR_ADM_NAV_06_a_custom_field_shows_its_records_role_rules_templates_and_policies_and_its_list_shows_the_field()
    {
        var (admin, hr, system) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "hr_admin"), BaselineSeed.SystemUserId);
        var (list, field, key) = (Guid.CreateVersion7(), Guid.CreateVersion7(), "zone_" + Unique);
        await _h.ExecAsync("insert into cfg.option_lists (id, code, name_i18n, is_system, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Zones\"}', false, now(), $3, now(), $3)", Ct, list, key, system);
        await _h.ExecAsync("""
            insert into cfg.option_list_items (id, list_id, code, label_i18n, seq, is_active, attributes, created_at, created_by, updated_at, updated_by) values ($1, $2, 'north', '{"en":"North"}', 10, true, '{}', now(), $3, now(), $3)
            """, Ct, Guid.CreateVersion7(), list, system);
        await _h.ExecAsync("""
            insert into cfg.custom_field_defs (id, entity_type, field_key, data_type, option_list_id, label_i18n, validation, is_required, is_unique, seq, version, status, created_at, created_by, updated_at, updated_by)
            values ($1, 'hrm.employments', $2, 'choice', $3, '{"en":"Zone"}', '{}', false, false, 10, 1, 'active', now(), $4, now(), $4)
            """, Ct, field, key, list, system);
        try
        {
            Assert.Equal(["Zone"], (await UsesAsync(admin, $"/api/cfg/option-lists/{list}"))["custom_field"].Names);
            Assert.Empty(await UsesAsync(admin, $"/api/cfg/custom-fields/{field}"));

            _ = await _h.RoleAsync(Ct, ["hrm.employments.read"], null, [("hrm.employments", "custom." + key, "hidden")]);
            var company = await _h.CompanyAsync(Ct);
            await _h.RowAsync("hrm.employments", company, new Dictionary<string, object?> { ["custom"] = JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "north" }) }, Ct);
            var from = _h.Today.AddDays(-100);
            var (policy, _) = await _h.ActivePolicyAsync(hr, company, "test_leave", new { days = 20 }, from, Ct);
            var set = await _h.ActivateSetAsync(hr, company, "test_leave", from, Ct, (policy, 1, [new { attribute = "custom", field = key, @operator = "equals", values = North }]));
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);

            var uses = await UsesAsync(admin, $"/api/cfg/custom-fields/{field}");
            Assert.Equal((1L, 1L, 1L), (uses["record"].Count, uses["role"].Count, uses["policy"].Count));
            Assert.Equal(1L, (await UsesAsync(hr, $"/api/hrm/policies/{policy}"))["policy_assignment"].Count);
            Assert.StartsWith("Policy P", Assert.Single((await UsesAsync(await BothAsync(), $"/api/cfg/custom-fields/{field}"))["policy"].Names), StringComparison.Ordinal);
        }
        finally
        {
            await _h.ExecAsync("update cfg.custom_field_defs set status = 'retired' where id = $1", Ct, field);
        }
    }

    [Fact]
    public async Task FR_ADM_NAV_06_a_template_shows_the_bank_accounts_that_write_their_salary_file_with_it()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (template, code) = (Guid.CreateVersion7(), "bank-" + Unique);
        await _h.ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, language, source, is_active, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Bank file"}', 'bank_file', 'hrm.payment_batches', 'en', 'tenant', true, now(), $3, now(), $3)
            """, Ct, template, code, BaselineSeed.SystemUserId);
        Assert.Empty(await UsesAsync(admin, $"/api/doc/templates/{template}"));
        await _h.RowAsync("org.company_bank_accounts", await _h.CompanyAsync(Ct), new Dictionary<string, object?> { ["salary_file_format"] = code }, Ct);
        Assert.Equal(1L, (await UsesAsync(admin, $"/api/doc/templates/{template}"))["bank_account"].Count);
    }

    [Fact]
    public async Task FR_ADM_NAV_06_N1_a_use_that_has_ended_ends_with_the_customers_own_day()
    {
        var role = await _h.RoleAsync(Ct, ["org.org_units.read"]);
        var midnight = new DateTimeOffset(_h.Clock.UtcNow.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var day = DateOnly.FromDateTime(midnight.UtcDateTime);
        await _h.AssignAsync(await _h.UserAsync(Ct), role, null, day.AddDays(-9), day.AddDays(1), Ct); // its last day is that day
        async Task<bool> UsedAsync(TimeSpan utcTime)
        {
            _h.Clock.Advance(midnight + utcTime - _h.Clock.UtcNow);
            return (await UsesAsync(await _h.UserAsync(Ct, null, "tenant_admin"), $"/api/iam/roles/{role}")).ContainsKey("person");
        }

        try
        {
            Assert.True(await UsedAsync(TimeSpan.FromHours(18.5))); // 23:30 in Karachi: still that day
            Assert.False(await UsedAsync(TimeSpan.FromHours(19.5))); // 00:30 there: the next day has begun, five hours before it does in UTC
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    private async Task<Guid> BothAsync()
    {
        var user = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["cfg.custom_field_defs.read"]), null, _h.Today, null, Ct);
        return user;
    }
}
