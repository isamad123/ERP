using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Devices;

/// <summary>
/// R-2698 (FR-HRM-MSEC-09, MOB-81, FR-ADM-SEC-05): what the customer itself classes as pay follows the phone check of pay from that moment on, in the lists and records the generator made, in the customer's own
/// tables and in their exports. In a customer of its own, because a class holds for the whole customer.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ClassedPayTests(TenancyFixture fx)
{
    private const string StepUp = "errors.iam.step_up.required";

    private static readonly string[] Rights =
    [
        "org.locations.read", "org.locations.create", "hrm.employment_assignments.read", "hrm.persons.read", "cfg.custom_records.read", "cfg.custom_records.write", "itg.exports.run",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task R2698_FR_HRM_MSEC_09_MOB_81_FR_ADM_SEC_05_what_the_customer_classes_as_pay_asks_a_phone_from_then_on_and_never_a_browser()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "cp");
        await Location.LocationRig.LicenseAsync(fx, h.Code); // the add-on mobile.apps
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var company = await h.ScalarAsync<Guid>("select id from org.companies order by created_at limit 1", Ct);
        var branch = await h.ScalarAsync<Guid>("select id from org.branches where company_id = $1 order by created_at limit 1", Ct, company);
        var made = await h.PostAsync(admin, "/api/org/locations", new { companyId = company, branchId = branch, code = "SITE1", nameI18n = new { en = "Site" }, address = new { line1 = "1 Mall Road" }, regionCode = "PB", timeZone = "Asia/Karachi" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var location = made.Json.GetProperty("id").GetGuid();
        var table = await h.PostAsync(admin, "/api/cfg/custom-objects", new
        {
            code = "bonus_note", name = new { en = "Note" }, fields = new[] { new { key = "figure", type = "text", label = new { en = "Figure" } } }, readRoles = Array.Empty<string>(), writeRoles = Array.Empty<string>(),
        }, Ct);
        Assert.True(table.Status == HttpStatusCode.Created, table.Body);
        var record = await h.PostAsync(admin, "/api/custom/bonus_note", new { companyId = company, values = new { figure = "77001" } }, Ct);
        Assert.True(record.Status == HttpStatusCode.Created, record.Body);

        var person = await h.UserAsync(Ct);
        await h.AssignAsync(person, await h.RoleAsync(Ct, Rights, [("*", "all")], [("*", "class:salary", "read_only")]), null, h.Today.AddDays(-1), null, Ct);
        var without = await h.UserAsync(Ct); // no right to any of it
        var phone = await h.PhoneAsync(person, Ct);
        var barred = await h.PhoneAsync(without, Ct);

        string[] locations = [$"/api/org/locations?companyId={company}", $"/api/org/locations/{location}"];
        string[] assignments = ["/api/hrm/employment-assignments?limit=5"];
        string[] people = ["/api/hrm/persons?limit=5"];
        string[] own = [$"/api/custom/bonus_note?companyId={company}", $"/api/custom/bonus_note/{record.Json.GetProperty("id").GetGuid()}"];
        object Export(string source, string field) => new { source, format = "csv", companyId = company, language = "en", reason = "TEST", columns = new[] { new { field, label = "Value" } } };
        (string Source, string Field)[] lists = [("org.locations", "regionCode"), ("hrm.employment_assignments", "fte")]; // a customer's own table has no list to export

        // Nothing classed: a phone reads all of it, as before.
        foreach (var path in (string[])[.. locations, .. assignments, .. people, .. own])
        {
            await OpenAsync(path);
        }

        foreach (var (source, field) in lists)
        {
            var started = await phone.SendAsync(HttpMethod.Post, "/api/itg/exports", Export(source, field));
            Assert.True(started.Status is HttpStatusCode.Accepted or HttpStatusCode.Created or HttpStatusCode.OK, $"{source}: {started.Body}");
        }

        // Each class closes its own table and no other.
        await ClassAsync("org.locations", "region_code");
        await ClosedAsync(locations);
        foreach (var path in (string[])[.. assignments, .. people, .. own])
        {
            await OpenAsync(path);
        }

        await ClassAsync("hrm.employment_assignments", "fte");
        await ClosedAsync(assignments);
        await ClassAsync("cfg.custom_records", "data");
        await ClosedAsync(own);
        var write = await phone.SendAsync(HttpMethod.Post, "/api/custom/bonus_note", new { companyId = company, values = new { figure = "77002" } });
        Assert.True(write.Status == HttpStatusCode.Forbidden && write.Text("title") == StepUp, write.Body); // it would answer the record
        foreach (var (source, field) in lists)
        {
            var refused = await phone.SendAsync(HttpMethod.Post, "/api/itg/exports", Export(source, field));
            Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Text("title") == StepUp, $"{source}: {refused.Body}");
            Assert.NotEqual(StepUp, (await h.PostAsync(person, "/api/itg/exports", Export(source, field), Ct)).Text("title"));
        }

        // A field the customer made itself: the product refuses a class on one today; the check already follows it, should a later version allow it.
        await OpenAsync(people[0]);
        await h.ExecAsync("""
            insert into cfg.field_classifications (id, resource_type, field_key, field_class, reason, created_at, created_by, updated_at, updated_by) values ($1, 'hrm.persons', 'custom.allowance', 'salary', 'TEST', now(), $2, now(), $2)
            """, Ct, Guid.CreateVersion7(), admin);
        await ClassAsync("org.branches", "code"); // any change through the page makes the host read the classes again
        await ClosedAsync(people);

        // Without the right the refusal is the ordinary one, whatever the phone's state.
        Assert.Equal("errors.access.forbidden", (await barred.GetAsync(assignments[0])).Text("title"));

        // The password proven again opens them, on that phone only.
        await h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, h.Clock.UtcNow);
        foreach (var path in (string[])[.. locations, .. assignments, .. people, .. own])
        {
            await OpenAsync(path);
        }

        Assert.Contains("77001", (await phone.GetAsync(own[0])).Body, StringComparison.Ordinal);

        async Task OpenAsync(string path)
        {
            var answer = await phone.GetAsync(path);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{path}: {answer.Body}");
        }

        async Task ClosedAsync(string[] paths)
        {
            foreach (var path in paths)
            {
                var answer = await phone.GetAsync(path);
                Assert.True(answer.Status == HttpStatusCode.Forbidden && answer.Text("title") == StepUp && answer.Text("function") == "hrm.payslip.view", $"{path}: {answer.Body}");
                var browser = await h.GetAsync(person, path, Ct);
                Assert.True(browser.Status == HttpStatusCode.OK, $"{path}: {browser.Body}");
            }
        }

        async Task ClassAsync(string resource, string field)
        {
            var given = await h.PostAsync(admin, "/api/cfg/field-classifications", new { resource, fieldKey = field, fieldClass = "salary", reason = "TEST" }, Ct);
            Assert.True(given.Status == HttpStatusCode.Created, given.Body);
        }
    }
}
