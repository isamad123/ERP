#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Publications;

/// <summary>
/// Policy publications (slice S1.24c; FR-HRM-DOC-06, FR-XM-05) through the real API, the real file store, the daily job and a real PostgreSQL: a policy published to one company reaches only its
/// employees, reminders go to those who have not accepted, the report shows 90 percent after nine of ten accept and names the tenth.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PublicationTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Publications = "/api/hrm/policy-publications";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static byte[] Pdf(string extra) => Encoding.UTF8.GetBytes("%PDF-1.7\nA policy. " + extra + "\n");

    private async Task<(HttpStatusCode Status, JsonElement Body)> FormAsync(Guid user, HttpMethod method, string path, IEnumerable<(string Name, string Value)> fields, byte[]? file = null, string fileName = "policy.pdf", string contentType = "application/pdf")
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        if (file is not null)
        {
            var content = new ByteArrayContent(file);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(content, "file", fileName);
        }

        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = form };
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private async Task<JsonElement> DraftAsync(ReportOrg o, string code, string rule = "{\"conditions\":[]}", string title = "Code of conduct", bool requiresAck = true)
    {
        var made = await FormAsync(o.Hr, HttpMethod.Post, Publications, [("companyId", o.Company.ToString()), ("policyCode", code), ("titleEn", title), ("titleUr", "ضابطہ اخلاق"), ("audienceRule", rule), ("requiresAck", requiresAck ? "true" : "false")], Pdf(code));
        Assert.True(made.Status == HttpStatusCode.Created, made.Body.ToString());
        return made.Body;
    }

    private async Task<JsonElement> PublishAsync(ReportOrg o, JsonElement draft)
    {
        var published = await _h.PostAsync(o.Hr, $"{Publications}/{draft.GetProperty("id").GetGuid()}/publish", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        return published.Json;
    }

    private async Task DispatchAndRunAsync(string job)
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await rig.QueueAsync(job, ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
    }

    [Fact]
    public async Task S124c_FR_HRM_DOC_06_a_policy_published_to_one_company_reaches_only_its_employees_and_the_report_shows_ninety_percent_and_names_the_tenth()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var other = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var people = new List<(Guid Employment, Guid User)>();
        for (var i = 0; i < 10; i++)
        {
            people.Add(await o.HireAsync());
        }

        var (_, outsider) = await other.HireAsync();

        // HR makes a draft with the PDF; the employee sees nothing of a draft and cannot make one.
        var draft = await DraftAsync(o, "conduct");
        Assert.Equal("draft", draft.GetProperty("status").GetString());
        Assert.Equal(1, draft.GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await FormAsync(people[0].User, HttpMethod.Post, Publications, [("companyId", o.Company.ToString()), ("policyCode", "x"), ("titleEn", "X")], Pdf("x"))).Status);
        Assert.Empty((await _h.GetAsync(people[0].User, $"{Publications}/mine", Ct)).Json.GetProperty("items").EnumerateArray());

        var published = await PublishAsync(o, draft);
        var id = published.GetProperty("id").GetGuid();
        Assert.Equal("published", published.GetProperty("status").GetString());
        Assert.Equal(10, published.GetProperty("audience").GetInt32());
        Assert.Equal(10, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.policy.published' and aggregate_id = $1", Ct, id));

        // It reaches this company's employees and nobody of the other company.
        foreach (var (_, user) in people)
        {
            Assert.Contains(id.ToString(), (await _h.GetAsync(user, $"{Publications}/mine", Ct)).Body, StringComparison.Ordinal);
        }

        Assert.Empty((await _h.GetAsync(outsider, $"{Publications}/mine", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(outsider, $"{Publications}/{id}/acknowledge", new { }, Ct)).Status);

        // Nine accept (twice is the same acceptance); the report shows 90 percent and names the tenth.
        foreach (var (_, user) in people.Take(9))
        {
            var accepted = await _h.PostAsync(user, $"{Publications}/{id}/acknowledge", new { }, Ct);
            Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
            Assert.True(accepted.Json.GetProperty("acknowledged").GetBoolean());
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[0].User, $"{Publications}/{id}/acknowledge", new { }, Ct)).Status);
        Assert.Equal(9, await _h.ScalarAsync<long>("select count(*) from hrm.policy_acknowledgements where publication_id = $1", Ct, id));
        var report = (await _h.GetAsync(o.Hr, $"{Publications}/{id}/report", Ct)).Json;
        Assert.Equal(10, report.GetProperty("audience").GetInt32());
        Assert.Equal(9, report.GetProperty("acknowledged").GetInt32());
        Assert.Equal(1, report.GetProperty("pending").GetInt32());
        Assert.Equal(90m, report.GetProperty("percent").GetDecimal());
        var tenthNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, people[9].Employment);
        var notYet = report.GetProperty("notYet").EnumerateArray().Single();
        Assert.Equal(tenthNo, notYet.GetProperty("employeeNo").GetString());
        Assert.Equal(JsonValueKind.Object, notYet.GetProperty("unit").ValueKind);

        // The daily job reminds only the tenth, once per interval of the setting (7 and 14 days by default).
        _h.Clock.Advance(TimeSpan.FromDays(8));
        await DispatchAndRunAsync("hrm.policy_audience_daily");
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.policy.reminder' and aggregate_id = $1", Ct, id));
        Assert.Equal(tenthNo, await _h.ScalarAsync<string>("select payload->>'employee_no' from hrm.outbox_messages where event_type = 'hrm.policy.reminder' and aggregate_id = $1", Ct, id));
        await DispatchAndRunAsync("hrm.policy_audience_daily");
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.policy.reminder' and aggregate_id = $1", Ct, id));
        _h.Clock.Advance(TimeSpan.FromDays(7));
        await DispatchAndRunAsync("hrm.policy_audience_daily");
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.policy.reminder' and aggregate_id = $1", Ct, id));
    }

    [Fact]
    public async Task S124c_FR_HRM_DOC_06_the_audience_follows_the_rule_a_new_joiner_is_added_by_the_daily_job_and_a_rule_that_reaches_nobody_is_refused()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (first, _) = await o.HireAsync();
        var unit = o.Place.OrgUnit;
        var rule = JsonSerializer.Serialize(new { conditions = new[] { new { attribute = "unit", @operator = "in", values = new[] { unit }, subUnits = true } } });
        var draft = await DraftAsync(o, "unit-rule", rule);
        var published = await PublishAsync(o, draft);
        var id = published.GetProperty("id").GetGuid();
        Assert.Equal(1, published.GetProperty("audience").GetInt32());

        var (joiner, joinerUser) = await o.HireAsync();
        Assert.Empty((await _h.GetAsync(joinerUser, $"{Publications}/mine", Ct)).Json.GetProperty("items").EnumerateArray());
        await DispatchAndRunAsync("hrm.policy_audience_daily");
        Assert.Contains(id.ToString(), (await _h.GetAsync(joinerUser, $"{Publications}/mine", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(2, (await _h.GetAsync(o.Hr, $"{Publications}/{id}", Ct)).Json.GetProperty("audience").GetInt32());
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.policy.published' and aggregate_id = $1 and payload->>'employment_id' = $2", Ct, id, joiner.ToString()));

        // A rule that reaches nobody (a unit that does not exist) cannot be published, and a rule with an attribute outside the list is refused at once.
        var nobody = await DraftAsync(o, "nobody", JsonSerializer.Serialize(new { conditions = new[] { new { attribute = "unit", @operator = "in", values = new[] { Guid.NewGuid() } } } }));
        var refused = await _h.PostAsync(o.Hr, $"{Publications}/{nobody.GetProperty("id").GetGuid()}/publish", new { rowVersion = nobody.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        var bad = await FormAsync(o.Hr, HttpMethod.Post, Publications, [("companyId", o.Company.ToString()), ("policyCode", "bad-rule"), ("titleEn", "Bad"), ("audienceRule", "{\"conditions\":[{\"attribute\":\"salary\",\"operator\":\"in\",\"values\":[\"1\"]}]}")], Pdf("bad"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.NotEqual(Guid.Empty, first);
    }

    [Fact]
    public async Task S124c_FR_HRM_DOC_06_FR_XM_05_a_new_version_supersedes_the_old_one_and_asks_again_and_a_published_publication_never_changes_and_can_be_withdrawn()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync();
        var v1 = await PublishAsync(o, await DraftAsync(o, "leave-policy", title: "Leave policy"));
        var v1Id = v1.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Publications}/{v1Id}/acknowledge", new { }, Ct)).Status);

        // A published publication cannot be changed (the service and the database both refuse).
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(o.Hr, $"{Publications}/{v1Id}", new { title = new { en = "Changed" }, rowVersion = v1.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("update hrm.policy_publications set title_i18n = '{\"en\":\"x\"}'::jsonb where id = $1", Ct, v1Id));

        // The new version starts as a draft that needs its own file, supersedes the old one when published and asks everybody again.
        var started = await _h.PostAsync(o.Hr, $"{Publications}/{v1Id}/new-version", new { }, Ct);
        Assert.Equal(HttpStatusCode.Created, started.Status);
        Assert.Equal(2, started.Json.GetProperty("version").GetInt32());
        Assert.Equal(v1Id, started.Json.GetProperty("supersedesId").GetGuid());
        var v2Id = started.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Hr, $"{Publications}/{v1Id}/new-version", new { }, Ct)).Status); // one open draft at a time
        var unfiled = await _h.PostAsync(o.Hr, $"{Publications}/{v2Id}/publish", new { rowVersion = started.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, unfiled.Status); // a new version needs its new file
        var filed = await FormAsync(o.Hr, HttpMethod.Put, $"{Publications}/{v2Id}", [("titleEn", "Leave policy, second version"), ("rowVersion", started.Json.GetProperty("rowVersion").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture))], Pdf("second"));
        Assert.True(filed.Status == HttpStatusCode.OK, filed.Body.ToString());
        var v2 = await PublishAsync(o, filed.Body);
        Assert.Equal("published", v2.GetProperty("status").GetString());
        Assert.Equal("superseded", (await _h.GetAsync(o.Hr, $"{Publications}/{v1Id}", Ct)).Json.GetProperty("status").GetString());

        var mine = (await _h.GetAsync(user, $"{Publications}/mine", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        var current = Assert.Single(mine);
        Assert.Equal(v2Id, current.GetProperty("id").GetGuid());
        Assert.False(current.GetProperty("acknowledged").GetBoolean()); // asked again
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(user, $"{Publications}/{v1Id}/acknowledge", new { }, Ct)).Status); // the old version no longer takes acceptance
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Publications}/{v2Id}/acknowledge", new { }, Ct)).Status);

        // Withdrawing needs a reason, ends the asking and leaves the record.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Hr, $"{Publications}/{v2Id}/withdraw", new { reason = " ", rowVersion = v2.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var withdrawn = await _h.PostAsync(o.Hr, $"{Publications}/{v2Id}/withdraw", new { reason = "Replaced by the handbook", rowVersion = v2.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal("withdrawn", withdrawn.Json.GetProperty("status").GetString());
        Assert.Empty((await _h.GetAsync(user, $"{Publications}/mine", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(2, await _h.ScalarAsync<long>("select count(*) from hrm.policy_publications where company_id = $1 and policy_code = 'leave-policy'", Ct, o.Company));
    }

    [Fact]
    public async Task S124c_FR_HRM_DOC_06_the_files_are_pdf_only_and_a_person_without_the_right_cannot_publish_or_read_the_report_and_the_report_is_exported()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, user) = await o.HireAsync();
        var (_, other) = await o.HireAsync();
        var notPdf = await FormAsync(o.Hr, HttpMethod.Post, Publications, [("companyId", o.Company.ToString()), ("policyCode", "not-pdf"), ("titleEn", "Not a PDF")], Encoding.UTF8.GetBytes("plain text"), "policy.txt", "text/plain");
        Assert.Equal(HttpStatusCode.BadRequest, notPdf.Status);
        var untitled = await FormAsync(o.Hr, HttpMethod.Post, Publications, [("companyId", o.Company.ToString()), ("policyCode", "untitled")], Pdf("u"));
        Assert.Equal(HttpStatusCode.BadRequest, untitled.Status);

        var draft = await DraftAsync(o, "export-me");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"{Publications}/{draft.GetProperty("id").GetGuid()}/publish", new { rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var published = await PublishAsync(o, draft);
        var id = published.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Publications}/{id}/report", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Publications}/{id}/acknowledge", new { }, Ct)).Status);

        await _h.AssignAsync(o.Hr, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var asked = await _h.PostAsync(o.Hr, "/api/itg/exports", new
        {
            source = "hrm.policy_publication_report", query = new { publicationId = id }, format = "csv", companyId = o.Company, language = "en",
            columns = new[] { "employeeNo", "name", "unit", "status", "acknowledgedAt" }.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var exportId = asked.Json.GetProperty("id").GetGuid();
        await DispatchAndRunAsync("kernel.export_run");
        var view = await _h.GetAsync(o.Hr, $"/api/itg/exports/{exportId}", Ct);
        Assert.True(view.Json.GetProperty("status").GetString() == "done", view.Body);
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(o.Hr));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{exportId}/download", UriKind.Relative), Ct);
        var csv = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Contains("accepted", csv, StringComparison.Ordinal);
        Assert.Contains("pending", csv, StringComparison.Ordinal);
        Assert.NotEqual(Guid.Empty, (await _h.GetAsync(other, $"{Publications}/mine", Ct)).Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid());
    }
}
