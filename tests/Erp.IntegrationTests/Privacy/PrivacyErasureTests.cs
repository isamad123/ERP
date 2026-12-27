using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Privacy;

/// <summary>
/// S1.93 (CR-219, R-2847, R-2848; GHR-05, FR-HRM-PRV-04): an erasure that stops halfway keeps what it did, and one person has one waiting request of a kind, also when several are sent at once. Periods are
/// fictional (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PrivacyErasureTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Requests = "/api/hrm/privacy-requests";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(SettlementRig Rig, Guid Person)> LeaverAsync()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (employment, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        var contact = await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/contacts", new { kind = "mobile", value = "0300-4440004", isPrimary = true }, Ct);
        Assert.True(contact.Status == HttpStatusCode.Created, contact.Body);
        var child = await _h.PostAsync(r.Hr, $"/api/hrm/persons/{person}/relations", new { relation = "child", fullName = "TEST Child", dateOfBirth = "2015-02-02", isDependent = true }, Ct);
        Assert.True(child.Status == HttpStatusCode.Created, child.Body);
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-400), employment);
        foreach (var category in new[] { "contact", "family" })
        {
            await r.SettingAsync("hrm.privacy.retention." + category, 6);
        }

        return (r, person);
    }

    [Fact]
    public async Task S193_R_2847_GHR_05_an_erasure_that_stops_between_two_steps_keeps_what_the_first_did_and_the_end_adds_both_runs_up()
    {
        var (r, person) = await LeaverAsync();
        string[] both = ["contact", "family"];
        var asked = await _h.PostAsync(r.Hr, Requests, new { kind = "erasure", personId = person, reason = "TEST asked to be forgotten", categories = both }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync("hrm.erasure_approval", request, r.O.Approver)).Status);

        // The second step fails: the family rows of this person refuse a change.
        await _h.ExecAsync($"""
            create function hrm.test_s193_stop() returns trigger language plpgsql as $f$ begin raise exception 'TEST stop'; end $f$;
            create trigger test_s193_stop before update on hrm.person_relations for each row when (old.person_id = '{person}'::uuid) execute function hrm.test_s193_stop();
            """, Ct);
        try
        {
            HttpStatusCode? stopped = null;
            try
            {
                stopped = (await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct)).Status;
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                // The in-process host hands an unexpected failure to its caller.
            }

            Assert.NotEqual(HttpStatusCode.OK, stopped);
        }
        finally
        {
            await _h.ExecAsync("drop trigger test_s193_stop on hrm.person_relations; drop function hrm.test_s193_stop();", Ct);
        }

        // Halfway: the contact is gone, the request still waits and says what was done and what was under way.
        Assert.Equal(("approved", 0L), (await _h.ScalarAsync<string>("select status from hrm.privacy_requests where id = $1", Ct, request), await _h.ScalarAsync<long>("select count(*) from hrm.person_contacts where person_id = $1", Ct, person)));
        var halfway = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1", Ct, request)).RootElement.GetProperty("progress")[0];
        Assert.Equal(("contact", 1), (halfway.GetProperty("done")[0].GetProperty("category").GetString(), halfway.GetProperty("done")[0].GetProperty("deleted").GetInt32()));
        Assert.Equal("family", halfway.GetProperty("running").GetString());

        // Completed later: the record of the whole names both, and that the second step was interrupted once.
        var done = await _h.PostAsync(r.Hr, $"{Requests}/{request}/complete", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        var whole = done.Json.GetProperty("outcome").GetProperty("subjects")[0];
        var steps = whole.GetProperty("done").EnumerateArray().ToDictionary(d => d.GetProperty("category").GetString()!, d => (d.GetProperty("deleted").GetInt32(), d.GetProperty("anonymised").GetInt32()));
        Assert.Equal((1, 0), steps["contact"]);
        Assert.Equal((0, 1), steps["family"]);
        Assert.Equal(["family"], whole.GetProperty("interrupted").EnumerateArray().Select(c => c.GetString()));
        var stored = JsonDocument.Parse(await _h.ScalarAsync<string>("select outcome::text from hrm.privacy_requests where id = $1 and status = 'completed'", Ct, request)).RootElement;
        Assert.False(stored.TryGetProperty("progress", out _));
        Assert.Equal(2, stored.GetProperty("subjects")[0].GetProperty("done").GetArrayLength());
    }

    [Fact]
    public async Task S193_R_2848_FR_HRM_PRV_04_of_several_requests_for_one_person_sent_at_once_one_waits_and_the_others_are_refused()
    {
        var (r, person) = await LeaverAsync();
        foreach (var kind in new[] { "erasure", "access" })
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _h.PostAsync(r.Hr, Requests, new { kind, personId = person, reason = "TEST sent at once" }, Ct)));
            Assert.Single(answers, a => a.Status == HttpStatusCode.Created);
            Assert.All(answers.Where(a => a.Status != HttpStatusCode.Created), a => Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.privacy.pending"), (a.Status, a.Json.GetProperty("title").GetString())));
            Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.privacy_requests where person_id = $1 and kind = $2", Ct, person, kind));
        }
    }
    [Fact]
    public async Task S193_R_2856_FR_HRM_PRV_04_how_long_a_company_keeps_its_data_is_told_only_to_those_who_answer_its_privacy_requests()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var other = await _h.CompanyAsync(Ct);
        await r.SettingAsync("hrm.privacy.retention.contact", 7);
        var (mine, theirs, whole) = (await _h.UserAsync(Ct), await _h.UserAsync(Ct), await _h.UserAsync(Ct));
        var role = await _h.RoleAsync(Ct, ["hrm.privacy_requests.manage"], [("*", "all")]);
        await _h.AssignAsync(mine, role, r.Company, r.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(theirs, role, other, r.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(whole, role, null, r.Today.AddDays(-1), null, Ct);

        async Task<(HttpStatusCode, string?)> PeriodAsync(Guid user, Guid company)
        {
            var answer = await _h.GetAsync(user, $"/api/hrm/privacy/categories?companyId={company}", Ct);
            return (answer.Status, answer.Status == HttpStatusCode.OK ? answer.Json.EnumerateArray().Single(c => c.GetProperty("code").GetString() == "contact").GetProperty("retentionMonths").GetRawText() : null);
        }

        Assert.Equal((HttpStatusCode.OK, "7"), await PeriodAsync(mine, r.Company));
        Assert.Equal((HttpStatusCode.OK, "7"), await PeriodAsync(whole, r.Company));
        Assert.Equal((HttpStatusCode.OK, "null"), await PeriodAsync(theirs, other));
        Assert.Equal((HttpStatusCode.NotFound, null), await PeriodAsync(theirs, r.Company));
        Assert.Equal((HttpStatusCode.NotFound, null), await PeriodAsync(mine, other));

        // Without a company nobody is told a period: the kinds of data and what an erasure does with each.
        var kinds = await _h.GetAsync(theirs, "/api/hrm/privacy/categories", Ct);
        Assert.Equal(HttpStatusCode.OK, kinds.Status);
        Assert.All(kinds.Json.EnumerateArray(), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("retentionMonths").ValueKind));
    }
}
