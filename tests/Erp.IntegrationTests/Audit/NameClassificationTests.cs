using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Audit;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Audit;

/// <summary>
/// R-533 (product owner's ruling of 2026-12-08; slice file <c>docs/slices/R-533-name-classification.md</c>; GHR-02, GHR-05, spec 03 R-21) end to end through the real
/// API pipeline, the real access engine and a real PostgreSQL: names of persons and relatives are kept in the change log under the person's key, readable for a
/// permitted reader, masked for a role whose field rule masks the personal class, erased with the key; the access log records name reads under the name rule (R-600).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class NameClassificationTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string List = "/api/hrm/employee-list";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> RoleUserAsync(string[] permissions, (string Resource, string Field, string Access)[]? fields = null, Guid? company = null)
    {
        var user = await _h.UserAsync(Ct);
        var role = await _h.RoleAsync(Ct, permissions, [("*", "all")], fields);
        await _h.AssignAsync(user, role, company, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private static readonly (string, string, string)[] MaskedPersonal = [("hrm.persons", "class:personal", "masked"), ("hrm.person_relations", "class:personal", "masked")];

    [Fact]
    public async Task R_533_GHR_05_R21_names_are_encrypted_per_person_in_the_change_log_readable_to_a_permitted_reader_masked_otherwise_and_erased_with_the_key()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var hr = await RoleUserAsync(["hrm.persons.read", "hrm.persons.create", "hrm.person_relations.create", "hrm.person_relations.read", "aud.history.view"]);
        var created = await _h.PostAsync(hr, "/api/hrm/persons", new
        {
            firstName = "Zainab" + tag, middleName = "Mid" + tag, lastName = "Qureshi" + tag, nameLocal = "زینب" + tag, fatherOrSpouseName = "Father" + tag, gender = "female",
            relations = new[] { new { relation = "parent", fullName = "Relative" + tag } },
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var person = created.Json.GetProperty("id").GetGuid();

        // No name is readable in the stored change log: every one is under the person's key (subject), the person found from the row.
        var raw = await _h.ScalarAsync<string>("select string_agg(changes::text, ' ') from aud.change_log where subject_person_id = $1", Ct, person);
        Assert.DoesNotContain(tag, raw, StringComparison.Ordinal);
        foreach (var field in new[] { "first_name", "middle_name", "last_name", "name_local", "father_or_spouse_name" })
        {
            Assert.Equal("subject", await _h.ScalarAsync<string>(
                "select c ->> 'key' from aud.change_log l, jsonb_array_elements(l.changes) c where l.entity_type = 'hrm.persons' and l.entity_id = $1 and c ->> 'field' = $2", Ct, person, field));
        }

        Assert.Equal("subject", await _h.ScalarAsync<string>(
            "select c ->> 'key' from aud.change_log l, jsonb_array_elements(l.changes) c where l.entity_type = 'hrm.person_relations' and l.subject_person_id = $1 and c ->> 'field' = 'full_name'", Ct, person));

        // A permitted reader sees the names in the history and on the record; reading them writes an access-log row each time (one record).
        var history = await _h.GetAsync(hr, $"/api/aud/history/hrm.persons/{person}", Ct);
        Assert.True(history.Status == HttpStatusCode.OK, history.Body);
        Assert.Equal("Zainab" + tag, Change(history, "first_name").GetProperty("after").GetString());
        var before = await AccessRowsAsync(hr, person);
        Assert.Equal("Zainab" + tag, (await _h.GetAsync(hr, $"/api/hrm/persons/{person}", Ct)).Json.GetProperty("firstName").GetString());
        Assert.Equal("Zainab" + tag, (await _h.GetAsync(hr, $"/api/hrm/persons/{person}", Ct)).Json.GetProperty("firstName").GetString());
        Assert.Equal(before + 2, await AccessRowsAsync(hr, person));
        Assert.True(await _h.ScalarAsync<long>(
            "select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and fields @> array['first_name', 'middle_name', 'last_name', 'name_local', 'father_or_spouse_name'] and action = 'view'", Ct, hr, person) >= 2);

        // A role whose field rule masks the personal class sees the names masked on the record and in the history, and its reads are not logged.
        var masked = await RoleUserAsync(["hrm.persons.read", "hrm.person_relations.read", "aud.history.view"], MaskedPersonal);
        var record = (await _h.GetAsync(masked, $"/api/hrm/persons/{person}", Ct)).Json;
        Assert.StartsWith("****", record.GetProperty("firstName").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Zainab", record.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Qureshi", record.GetRawText(), StringComparison.Ordinal);
        var relatives = await _h.GetAsync(masked, $"/api/hrm/person-relations?personId={person}", Ct);
        Assert.True(relatives.Status == HttpStatusCode.OK, relatives.Body);
        Assert.DoesNotContain("Relative" + tag, relatives.Body, StringComparison.Ordinal);
        var maskedHistory = await _h.GetAsync(masked, $"/api/aud/history/hrm.persons/{person}", Ct);
        Assert.True(maskedHistory.Status == HttpStatusCode.OK, maskedHistory.Body);
        Assert.StartsWith("****", Change(maskedHistory, "first_name").GetProperty("after").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Zainab" + tag, maskedHistory.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1", Ct, masked));

        // Erasure destroys the person's key: every name in the log reads as erased, and the chain still verifies.
        var services = _h.App.Services;
        var tenant = await services.GetRequiredService<ITenantDirectory>().FindByHostAsync(TenancyFixture.HostOf(_h.Code), Ct);
        var source = await services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant!, Ct);
        Assert.True(await new SubjectKeyService(new FixedTenant(source), _h.Clock, new SystemAuditContext()).DestroyAsync(person, "test erasure", Ct));
        var erased = await _h.GetAsync(hr, $"/api/aud/history/hrm.persons/{person}", Ct);
        Assert.DoesNotContain(tag, erased.Body, StringComparison.Ordinal);
        foreach (var field in new[] { "first_name", "middle_name", "last_name", "name_local", "father_or_spouse_name" })
        {
            Assert.True(Change(erased, field).GetProperty("erased").GetBoolean(), field);
        }

        var relativeHistory = await _h.GetAsync(hr, $"/api/aud/history/hrm.person_relations/{await _h.ScalarAsync<Guid>("select id from hrm.person_relations where person_id = $1", Ct, person)}", Ct);
        Assert.True(relativeHistory.Status == HttpStatusCode.OK, relativeHistory.Body);
        Assert.True(Change(relativeHistory, "full_name").GetProperty("erased").GetBoolean());

        var tenantAdmin = await _h.UserAsync(Ct, null, "tenant_admin");
        var verify = await _h.PostAsync(tenantAdmin, "/api/aud/verify", new { from = _h.Today.AddDays(-1), to = _h.Today }, Ct);
        Assert.True(verify.Json.GetProperty("intact").GetBoolean(), verify.Body);
    }

    [Fact]
    public async Task R_600_GHR_02_a_name_only_list_is_logged_once_per_user_table_and_day_a_record_and_a_list_with_another_classed_field_every_time()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var hr = await RoleUserAsync(["hrm.persons.read", "hrm.persons.create"]);
        // The lists below are filtered by a nationality no other test uses (a user-assigned ISO code), so they always hold this person and its birth date.
        await _h.ExecAsync("insert into ref.countries (code, name_i18n, is_active) values ('XN', '{\"en\": \"TEST R-533\"}'::jsonb, true) on conflict (code) do nothing", Ct);
        var created = await _h.PostAsync(hr, "/api/hrm/persons", new { firstName = "Listed" + tag, lastName = "Person", gender = "male", dateOfBirth = "1990-01-01", nationalityCode = "XN" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var person = created.Json.GetProperty("id").GetGuid();
        const string Newest = "/api/hrm/persons?nationalityCode=XN&limit=200";

        // A reader whose role hides the date of birth (and religion) sees only names: many lists in a day are one row.
        var namesOnly = await RoleUserAsync(["hrm.persons.read"], [("hrm.persons", "date_of_birth", "hidden"), ("hrm.persons", "religion", "hidden")]);
        for (var i = 0; i < 3; i++)
        {
            var page = await _h.GetAsync(namesOnly, Newest, Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            Assert.Contains("Listed" + tag, page.Body, StringComparison.Ordinal);
        }

        Assert.Equal(1L, await ListRowsAsync(namesOnly));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and entity_id is null and 'first_name' = any(fields) and not 'date_of_birth' = any(fields)", Ct, namesOnly));

        // One record is logged every time.
        await _h.GetAsync(namesOnly, $"/api/hrm/persons/{person}", Ct);
        await _h.GetAsync(namesOnly, $"/api/hrm/persons/{person}", Ct);
        Assert.Equal(2L, await AccessRowsAsync(namesOnly, person));
        Assert.Equal(1L, await ListRowsAsync(namesOnly));

        // The next day (UTC) the first list writes a row again.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await _h.GetAsync(namesOnly, Newest, Ct);
        await _h.GetAsync(namesOnly, Newest, Ct);
        Assert.Equal(2L, await ListRowsAsync(namesOnly));
        _h.Clock.Reset();

        // A list that also shows a date of birth is logged every time, names listed with it.
        var reader = await RoleUserAsync(["hrm.persons.read"]);
        await _h.GetAsync(reader, Newest, Ct);
        await _h.GetAsync(reader, Newest, Ct);
        Assert.Equal(2L, await ListRowsAsync(reader));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id is null and 'date_of_birth' = any(fields) and 'first_name' = any(fields)", Ct, reader));
    }

    [Fact]
    public async Task R_533_R_601_GHR_02_the_employee_list_masks_names_for_a_masking_role_which_cannot_find_a_person_by_name_and_logs_names_under_the_rule()
    {
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var hr = await RoleUserAsync(["hrm.employments.read", "hrm.employments.create", "hrm.employment_assignments.read", "hrm.persons.read", "hrm.persons.create"], null, company);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var boss = await HireAsync(hr, company, place, "Chief" + tag, null);
        var member = await HireAsync(hr, company, place, "Sana" + tag, boss);

        // HR finds the person by name and sees the manager's name; a day of lists is one access-log row of names.
        var found = await _h.GetAsync(hr, $"{List}?companyId={company}&search=sana{tag}", Ct);
        Assert.True(found.Status == HttpStatusCode.OK, found.Body);
        var row = found.Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(member.ToString(), row.GetProperty("id").GetString());
        Assert.Equal("Sana" + tag, row.GetProperty("person").GetProperty("firstName").GetString());
        Assert.Equal("Chief" + tag + " Listed", row.GetProperty("managerName").GetString());
        await _h.GetAsync(hr, $"{List}?companyId={company}", Ct);
        Assert.Equal(1L, await ListRowsAsync(hr));

        // A role that masks the personal class of persons: names masked, no manager name, and a search by name finds nobody (the number still does).
        var masked = await RoleUserAsync(["hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read"], MaskedPersonal, company);
        var all = await _h.GetAsync(masked, $"{List}?companyId={company}", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.DoesNotContain("Sana" + tag, all.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Chief" + tag, all.Body, StringComparison.Ordinal);
        var maskedRow = all.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == member.ToString());
        Assert.StartsWith("****", maskedRow.GetProperty("person").GetProperty("firstName").GetString(), StringComparison.Ordinal);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, maskedRow.GetProperty("managerName").ValueKind);
        Assert.Empty((await _h.GetAsync(masked, $"{List}?companyId={company}&search=sana{tag}", Ct)).Json.GetProperty("items").EnumerateArray());
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, member);
        Assert.Single((await _h.GetAsync(masked, $"{List}?companyId={company}&search={number}", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(0L, await ListRowsAsync(masked));
    }

    [Fact]
    public async Task R_533_R_601_GHR_02_the_hr_people_report_masks_names_for_a_masking_role_its_search_skips_masked_names_and_names_shown_are_logged()
    {
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var hr = await RoleUserAsync(["hrm.employments.read", "hrm.employments.create", "hrm.employment_assignments.read", "hrm.persons.read", "hrm.persons.create", "hrm.reports.hr.read"], null, company);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var member = await HireAsync(hr, company, place, "Hira" + tag, null);
        var report = $"/api/hrm/hr-reports/employee_master?companyId={company}";

        var seen = await _h.GetAsync(hr, report + $"&search=hira{tag}", Ct);
        Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
        var row = seen.Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("Hira" + tag, row.GetProperty("firstName").GetString());
        Assert.Equal("Listed", row.GetProperty("lastName").GetString());
        Assert.Equal(1L, await ListRowsAsync(hr));

        // A report reader who reads no person record has no field rule on names: the report's permission and scope decide, as before (no screen loses its names).
        var plain = await RoleUserAsync(["hrm.employments.read", "hrm.reports.hr.read"], null, company);
        Assert.Contains("Hira" + tag, (await _h.GetAsync(plain, report + $"&search=hira{tag}", Ct)).Body, StringComparison.Ordinal);

        var masked = await RoleUserAsync(["hrm.employments.read", "hrm.reports.hr.read", "hrm.persons.read"], MaskedPersonal, company);
        var all = await _h.GetAsync(masked, report, Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.DoesNotContain("Hira" + tag, all.Body, StringComparison.Ordinal);
        var maskedRow = all.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetString() == member.ToString());
        Assert.StartsWith("****", maskedRow.GetProperty("firstName").GetString(), StringComparison.Ordinal);
        Assert.Empty((await _h.GetAsync(masked, report + $"&search=hira{tag}", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(0L, await ListRowsAsync(masked));

        var hidden = await RoleUserAsync(["hrm.employments.read", "hrm.reports.hr.read", "hrm.persons.read"], [("hrm.persons", "first_name", "hidden"), ("hrm.persons", "last_name", "hidden")], company);
        var hiddenRow = (await _h.GetAsync(hidden, report, Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetString() == member.ToString());
        Assert.Equal(string.Empty, hiddenRow.GetProperty("firstName").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, hiddenRow.GetProperty("lastName").ValueKind);
    }

    private async Task<Guid> HireAsync(Guid hr, Guid company, (Guid OrgUnit, Guid Branch) place, string first, Guid? manager)
    {
        var body = EmploymentTestSupport.HireBody(company, place, newPerson: new { firstName = first, lastName = "Listed", gender = "female" }, joining: "2024-01-10", manager: manager);
        var answer = await _h.PostAsync(hr, "/api/hrm/employments", body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("employment").GetProperty("id").GetGuid();
    }

    private Task<long> AccessRowsAsync(Guid user, Guid entity) =>
        _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and entity_id = $2", Ct, user, entity);

    private Task<long> ListRowsAsync(Guid user) =>
        _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and entity_id is null", Ct, user);

    private static System.Text.Json.JsonElement Change(Answer history, string field) =>
        history.Json.EnumerateArray().SelectMany(e => e.GetProperty("changes").EnumerateArray()).First(c => c.GetProperty("field").GetString() == field);

    private sealed class FixedTenant(System.Data.Common.DbDataSource source) : Erp.BuildingBlocks.Application.Tenancy.ITenantConnectionProvider
    {
        public System.Data.Common.DbDataSource DataSource => source;
    }
}
