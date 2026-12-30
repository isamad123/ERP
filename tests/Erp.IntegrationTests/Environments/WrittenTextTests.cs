using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Environments;

/// <summary>
/// Review G31 M1 (R-3591): somebody's name in a text people write in their own words never reaches a test copy, whatever thing the text describes; the codes and names the product needs stay.
/// L1 (R-3593): what is left of a copy that could not be removed is never called retired.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-TEN-05")]
public sealed class WrittenTextTests(TenancyFixture fx)
{
    private const string Name = "Zarmeenagul";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Words => $"as {Name} asked before leaving";

    private static string I18n => JsonSerializer.Serialize(new { en = Words, ur = Words });

    /// <summary>Every column of the review and of the second look: a table, its column and what is written there.</summary>
    private static readonly (string Table, string Column, string Value)[] Written =
    [
        ("hrm.compliance_obligations", "description", Words), ("hrm.job_versions", "change_reason", Words), ("hrm.job_versions", "description", Words), ("hrm.job_versions", "responsibilities", Words),
        ("hrm.job_versions", "qualifications", Words), ("hrm.kb_article_versions", "body", Words), ("hrm.location_purposes", "purpose", Words), ("hrm.location_purposes", "note", Words),
        ("hrm.location_purposes", "legal_basis", Words), ("hrm.location_purposes", "data_category", Words), ("hrm.task_checkpoints", "title", Words), ("hrm.task_templates", "title", Words),
        ("hrm.task_templates", "instructions", Words), ("hrm.task_templates", "deliverables", Words), ("hrm.task_types", "description", Words), ("hrm.pay_period_rates", "source_text", Words),
        ("hrm.company_contributions", "base_source", Words), ("hrm.location_notices", "body", Words), ("hrm.trail_notices", "body", Words), ("hrm.job_postings", "description", Words),
        ("hrm.surveys", "title", Words), ("hrm.restructures", "name", Words), ("hrm.headcount_plans", "name", Words), ("hrm.headcount_plans", "scenario", Words), ("hrm.rosters", "name", Words),
        ("hrm.geo_fences", "label", Words), ("hrm.parallel_run_lines", "explanation", Words),
        ("hrm.helpdesk_canned", "body_i18n", I18n), ("hrm.posting_questions", "text_i18n", I18n), ("hrm.pipeline_stages", "message_i18n", I18n), ("hrm.checklist_items", "title_i18n", I18n),
        ("hrm.checklist_template_items", "title_i18n", I18n), ("hrm.courses", "description_i18n", I18n), ("hrm.statutory_tables", "description_i18n", I18n), ("cfg.home_layouts", "welcome", I18n),
        ("cfg.custom_field_defs", "help_i18n", I18n), ("iam.sod_rules", "reason", Words), ("iam.sod_rules", "description_i18n", I18n), ("iam.roles", "description_i18n", I18n),
        ("hrm.surveys", "questions", $$"""[{"code": "q1", "type": "text", "text": "{{Words}}"}]"""), ("hrm.task_types", "checkpoints", $$"""[{"title": "{{Words}}", "required": true}]"""),
        ("hrm.task_templates", "checkpoints", $$"""[{"title": "{{Words}}", "required": true}]"""),
    ];

    [Fact]
    public async Task FR_KRN_TEN_05_G31_M1_a_name_in_a_text_people_write_never_reaches_a_copy_and_what_the_product_reads_stays()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "wt");
        await EnvironmentTests.LicenseAsync(fx, h.Code);
        var hr = await h.UserAsync(Ct, null, "hr_admin");
        var company = await h.DefaultCompanyAsync(Ct);
        await using var owner = await h.OwnerAsync(ct: Ct);
        await TenancyFixture.ExecAsync(owner, "insert into hrm.persons (id, person_no, first_name, last_name, gender, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'WT-1', $1, 'Durrani', 'unspecified', now(), $2, now(), $2)", Ct, Name, hr);
        var key = new AesGcmFieldEncryptor(Convert.FromBase64String((await fx.Secrets.GetAsync(TenantFieldKeys.Reference(h.Code), Ct))!), TenantFieldKeys.KeyVersion);
        foreach (var table in Written.GroupBy(w => w.Table))
        {
            var values = table.ToDictionary(w => w.Column, w => (object?)w.Value, StringComparer.Ordinal);
            if (table.Key is "iam.roles" or "iam.sod_rules")
            {
                values["source"] = "tenant";
            }

            if (table.Key == "hrm.geo_fences")
            {
                values["geometry"] = key.Encrypt("""{"type":"circle","centre":[31.5,74.3],"radius_m":100}"""u8.ToArray(), "hrm.geo_fences.geometry");
            }

            _ = await h.RowAsync(table.Key, company, values, Ct);
        }

        foreach (var (setting, value) in new[] { ("hrm.trail.legal_review_by", Name), ("cfg.branding.banner_en", Words), ("hrm.pay.minimum_wage_table", "pk.minimum_wage") })
        {
            await TenancyFixture.ExecAsync(owner, """
                insert into cfg.setting_values (id, setting_key, layer, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), $1, 'tenant', to_jsonb($2::text), now(), $3, now(), $3)
                """, Ct, setting, value, hr);
            await TenancyFixture.ExecAsync(owner, """
                insert into cfg.setting_value_history (id, setting_value_id, setting_key, layer, old_value, new_value, created_at, created_by) values (gen_random_uuid(), gen_random_uuid(), $1, 'tenant', to_jsonb($2::text), to_jsonb($2::text), now(), $3)
                """, Ct, setting, value, hr);
        }

        await TenancyFixture.ExecAsync(owner, """
            insert into cfg.text_overrides (id, catalogue, key, language, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'web', 'common.save', 'en', $1, now(), $2, now(), $2)
            """, Ct, Words, hr);
        var holding = await EnvironmentTests.FindAsync(owner, [Name]);
        Assert.Empty(Written.Select(w => w.Table).Except(holding.Select(f => f.Split(' ')[0]), StringComparer.Ordinal)); // every text was really written, and the search finds it
        const string Shipped = "select coalesce(string_agg(code || description_i18n::text, ',' order by code), '') from iam.roles where source = 'module' and description_i18n is not null";
        var roles = await TenancyFixture.ScalarTextAsync(owner, Shipped, Ct);

        var service = EnvironmentTests.Service(fx, h);
        var copy = await service.CreateAsync(fx.Admin, new EnvironmentRequest(h.Code, "sandbox", [], "tester@qa.example.test", [], 7), null, Ct);
        await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = copy.DatabaseName, Pooling = false }.ConnectionString))
        {
            await c.OpenAsync(Ct);
            Assert.Empty(await EnvironmentTests.FindAsync(c, [Name]));

            // What the product reads is as it was: a setting's code, the kinds in a questionnaire, the shipped roles' own texts.
            Assert.Equal(2, await TenancyFixture.CountAsync(c, """
                select (select count(*) from cfg.setting_values where setting_key = 'hrm.pay.minimum_wage_table' and value = '"pk.minimum_wage"')
                     + (select count(*) from cfg.setting_value_history where setting_key = 'hrm.pay.minimum_wage_table' and new_value = '"pk.minimum_wage"')
                """, Ct));
            Assert.Equal("q1 text", await TenancyFixture.ScalarTextAsync(c, "select (questions -> 0 ->> 'code') || ' ' || (questions -> 0 ->> 'type') from hrm.surveys", Ct));
            Assert.Equal(roles, await TenancyFixture.ScalarTextAsync(c, Shipped, Ct));
        }

        await service.RetireAsync(fx.Admin, copy.Code, "test over", Ct);
    }

    /// <summary>
    /// L1: the database of a copy that failed, and of one that was cut off, cannot be dropped (here: the server is told to keep it). The row goes on saying "creating", so the page shows it and it can be
    /// retired again; once the hindrance is gone, it goes.
    /// </summary>
    [Fact]
    public async Task FR_KRN_TEN_05_G31_L1_what_is_left_of_a_copy_is_never_called_retired_while_its_database_is_there()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "wl");
        await EnvironmentTests.LicenseAsync(fx, h.Code);
        var hr = await h.UserAsync(Ct, null, "hr_admin");
        var company = await h.DefaultCompanyAsync(Ct);
        await using var owner = await h.OwnerAsync(ct: Ct);
        await TenancyFixture.ExecAsync(owner, "insert into hrm.persons (id, person_no, first_name, last_name, gender, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'WL-1', $1, 'Durrani', 'unspecified', now(), $2, now(), $2)", Ct, Name, hr);
        _ = await h.RowAsync("hrm.courses", company, new Dictionary<string, object?> { ["url"] = $"https://learn.example.test/{Name}" }, Ct); // the check refuses the copy
        var service = EnvironmentTests.Service(fx, h);
        await using var server = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Pooling = false }.ConnectionString);
        await server.OpenAsync(Ct);
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        Task<string> StatusAsync() => TenancyFixture.ScalarTextAsync(cp, "select string_agg(d.status, ',' order by d.created_at) from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'sandbox'", Ct, h.Code);
        Task<long> KeptAsync(string database) => TenancyFixture.CountAsync(server, "select count(*) from pg_database where datname = $1", Ct, database);

        var name = Erp.Kernel.Infrastructure.ControlPlane.TenantLogins.EnvironmentDatabaseName(h.Code, "sandbox");
        var making = service.CreateAsync(fx.Admin, new EnvironmentRequest(h.Code, "sandbox", [], "tester@qa.example.test", [], 7), null, Ct);
        while (await KeptAsync(name) == 0)
        {
            Assert.False(making.IsCompleted, making.Exception?.ToString());
            await Task.Delay(20, Ct);
        }

        await TenancyFixture.ExecAsync(server, $"alter database {name} is_template true", Ct); // PostgreSQL never drops a template
        await Assert.ThrowsAsync<PostgresException>(() => making);
        Assert.Equal(("creating", 1), (await StatusAsync(), await KeptAsync(name)));
        await Assert.ThrowsAsync<PostgresException>(() => service.RetireAsync(fx.Admin, h.Code + "-sandbox", "away with it", Ct));
        Assert.Equal(("creating", 1), (await StatusAsync(), await KeptAsync(name)));

        await TenancyFixture.ExecAsync(server, $"alter database {name} is_template false", Ct);
        await service.RetireAsync(fx.Admin, h.Code + "-sandbox", "away with it", Ct);
        Assert.Equal(("retired", 0), (await StatusAsync(), await KeptAsync(name)));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'tenant.environment.retire' and details ->> 'code' = $1 and details ->> 'reason' = 'away with it'", Ct, h.Code));
    }
}
