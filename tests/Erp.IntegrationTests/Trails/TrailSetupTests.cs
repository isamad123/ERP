#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Trails;

/// <summary>
/// The company's side of trails through the real API and PostgreSQL (slice S1.81b, CR-199 Part B; R-1930 to R-1936, R-1947): the switch and what it needs, the rules and the second person,
/// who may be assigned by whom and from when, the notice and a person's answers.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "CR-199")]
public sealed class TrailSetupTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = TrailRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await TrailRig.HarnessAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => TrailRig.Iso(d);

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task<PostgresException> RefusedAsync(string sql, params object[] values) => await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));

    private static void Says(Answer answer, HttpStatusCode status, string key)
    {
        Assert.True(answer.Status == status, answer.Body);
        Assert.Contains(key, answer.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1914_R_1935_the_switch_needs_licence_legal_review_rules_and_notice_and_two_people_and_goes_off_at_once()
    {
        var r = await TrailRig.BareAsync(_h);
        async Task Missing(string key) => Assert.Contains(key, (await r.SettingAsync(r.Location.Admin, "hrm.trail.enabled", true)).Body, StringComparison.Ordinal);

        await Missing("errors.hrm.trail.switch.legal_review_missing");
        Says(await r.SettingAsync(r.Org.Hr, "hrm.trail.legal_review_on", Iso(r.Org.Today.AddDays(3))), HttpStatusCode.BadRequest, "errors.hrm.trail.switch.legal_date_invalid");
        Says(await r.SettingAsync(r.Org.Hr, "hrm.trail.legal_review_on", "last week"), HttpStatusCode.BadRequest, "errors.hrm.trail.switch.legal_date_invalid");
        await r.LegalReviewAsync(); // HR records it: no administrator of the settings is needed (R-1914)
        await Missing("errors.hrm.trail.switch.rules_missing");
        await r.RulesAsync(TrailRig.Rules(r.Org.Company));
        await Missing("errors.hrm.trail.switch.notice_missing");
        await r.NoticeAsync();
        var original = await fx.SetClaimAsync(_h.Code, "features", new JsonArray("platform.base", "hrm.core"), Ct);
        try
        {
            await Missing("errors.hrm.trail.switch.not_licensed");
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Org.Hr, $"{Root}/policy?companyId={r.Org.Company}", Ct)).Status); // an unlicensed function is not there
        }
        finally
        {
            await fx.RestoreClaimsAsync(_h.Code, original, CancellationToken.None);
        }

        // HR alone cannot switch on, nor one administrator; the switch is a company's, never the whole customer's.
        Assert.Equal(HttpStatusCode.Forbidden, (await r.SettingAsync(r.Second, "hrm.trail.enabled", true)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await r.SettingAsync(r.Location.ManagerUser, "hrm.trail.enabled", false)).Status);
        Assert.False((await _h.PutAsync(r.Location.Admin, "/api/cfg/settings/hrm.trail.enabled", new { layer = "tenant", value = true, reason = "test" }, Ct)).Status is HttpStatusCode.OK or HttpStatusCode.Accepted);
        await r.SwitchOnAsync();
        var state = await _h.GetAsync(r.Org.Hr, $"{Root}/policy?companyId={r.Org.Company}", Ct);
        Assert.True(state.Json.GetProperty("enabled").GetBoolean());

        // While it is on the record of the review may be changed, never emptied; off needs nobody else.
        Says(await r.SettingAsync(r.Org.Hr, "hrm.trail.legal_review_by", ""), HttpStatusCode.BadRequest, "errors.hrm.trail.switch.legal_review_in_use");
        Assert.Equal(HttpStatusCode.OK, (await r.SettingAsync(r.Second, "hrm.trail.enabled", false)).Status);
        Assert.False((await _h.GetAsync(r.Org.Hr, $"{Root}/policy?companyId={r.Org.Company}", Ct)).Json.GetProperty("enabled").GetBoolean());
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1911_R_1934_the_rules_have_no_defaults_and_more_than_a_year_or_a_looser_safeguard_waits_for_a_second_person()
    {
        var r = await TrailRig.BareAsync(_h);
        Task<Answer> Save(Dictionary<string, object?> rules, Guid? user = null) => _h.PostAsync(user ?? r.Org.Hr, Root + "/policy", rules, Ct);

        var empty = await Save(new() { ["companyId"] = r.Org.Company });
        Assert.True(empty.Status == HttpStatusCode.BadRequest, empty.Body);
        foreach (var field in new[] { "sampleIntervalMinutes", "minMovementM", "accuracyCeilingM", "maxPointsPerDay", "maxMinutesPerDay", "graceMinutes", "retentionDays" })
        {
            Assert.Contains(field, empty.Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Save(TrailRig.Rules(r.Org.Company), r.Location.ManagerUser)).Status);
        var shorter = TrailRig.Rules(r.Org.Company);
        shorter["displayDelayMinutes"] = 5;
        Says(await Save(shorter), HttpStatusCode.BadRequest, "errors.hrm.trail.number_range"); // no near-live view by a small delay

        // One year alone; a day more, any number of people assignable alone and an unprotected person need a second one.
        Assert.Equal(HttpStatusCode.Created, (await Save(TrailRig.Rules(r.Org.Company, 365, approvalAbove: null, guarded: [r.Location.ManagerEmployment]))).Status);
        async Task HeldThenApproved(Dictionary<string, object?> rules)
        {
            var held = await Save(rules);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            Assert.NotEqual(HttpStatusCode.OK, (await r.ApproveAsync(r.Org.Hr, held.Json.GetProperty("requestId").GetGuid())).Status);
            var approved = await r.ApproveAsync(r.Second, held.Json.GetProperty("requestId").GetGuid());
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        await HeldThenApproved(TrailRig.Rules(r.Org.Company, 366, approvalAbove: null, basedOn: 1, guarded: [r.Location.ManagerEmployment]));
        await HeldThenApproved(TrailRig.Rules(r.Org.Company, 366, approvalAbove: 5, basedOn: 2, guarded: [r.Location.ManagerEmployment]));
        await HeldThenApproved(TrailRig.Rules(r.Org.Company, 366, approvalAbove: 5, basedOn: 3));
        Assert.Equal(HttpStatusCode.Conflict, (await Save(TrailRig.Rules(r.Org.Company, 30, approvalAbove: 1, basedOn: 3))).Status); // somebody changed it since
        Assert.Equal(HttpStatusCode.Created, (await Save(TrailRig.Rules(r.Org.Company, 30, approvalAbove: 1, basedOn: 4))).Status); // stricter: at once
        Assert.Equal(3L, await CountAsync("select count(*) from hrm.trail_policies where company_id = $1 and approved_by = $2 and created_by = $3", r.Org.Company, r.Second, r.Org.Hr));

        // A version never changes and is never removed.
        Assert.Equal("ck_trail_policies_frozen", (await RefusedAsync("update hrm.trail_policies set retention_days = 9999 where company_id = $1 and version_no = 5", r.Org.Company)).ConstraintName);
        Assert.Equal("ck_trail_policies_frozen", (await RefusedAsync("delete from hrm.trail_policies where company_id = $1", r.Org.Company)).ConstraintName);
    }

    [Fact]
    public async Task S185_R_2215_R_2332_the_rules_and_the_assignments_name_everybody_they_hold_in_one_answer_as_far_as_the_reader_may_see_them()
    {
        var r = await TrailRig.BareAsync(_h);
        var (other, _) = await r.Org.HireAsync();
        var people = new[] { r.Location.Employment, other };
        var numbers = new List<string>();
        foreach (var id in people)
        {
            numbers.Add(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, id));
        }

        await r.RulesAsync(TrailRig.Rules(r.Org.Company, guarded: people));
        var held = await _h.PostAsync(r.Org.Hr, Root + "/assignments", r.Named(await r.EarliestAsync(), null, people), Ct);
        Assert.True((await r.ApproveAsync(r.Second, held.Json.GetProperty("requestId").GetGuid())).Status == HttpStatusCode.OK, held.Body);

        // Somebody who may set the rules and assign, but reads no further than their own team.
        await _h.AssignAsync(r.Location.ManagerUser, await _h.RoleAsync(Ct, ["hrm.trails.configure", "hrm.trails.assign"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        async Task<(int Held, string[] Named)> SeesAsync(Guid user, string path, string field, Func<System.Text.Json.JsonElement, int> count)
        {
            var answer = await _h.GetAsync(user, $"{Root}/{path}?companyId={r.Org.Company}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            var named = answer.Json.GetProperty(field).EnumerateArray().ToList();
            Assert.All(named, p => Assert.Equal(["employeeNo", "employmentId"], p.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal))); // a number, never a name
            Assert.All(named, p => Assert.Contains(p.GetProperty("employmentId").GetGuid(), people));
            return (count(answer.Json), [.. named.Select(p => p.GetProperty("employeeNo").GetString()!)]);
        }

        static int Protected(System.Text.Json.JsonElement a) => a.GetProperty("rules").GetProperty("protectedEmploymentIds").GetArrayLength();
        static int Assigned(System.Text.Json.JsonElement a) => a.GetProperty("items").EnumerateArray().Sum(i => i.GetProperty("employmentIds").GetArrayLength());
        foreach (var (path, field, count) in new[] { ("policy", "protectedPeople", (Func<System.Text.Json.JsonElement, int>)Protected), ("assignments", "numbers", Assigned) })
        {
            var hr = await SeesAsync(r.Org.Hr, path, field, count);
            Assert.Equal((2, string.Join(',', numbers.Order(StringComparer.Ordinal))), (hr.Held, string.Join(',', hr.Named.Order(StringComparer.Ordinal))));
            var manager = await SeesAsync(r.Location.ManagerUser, path, field, count);
            Assert.Equal((2, numbers[0]), (manager.Held, string.Join(',', manager.Named))); // the other one is held and counted, not named
        }

        // An assignment that is over cannot be changed: nobody has to be named for it.
        var row = (await _h.GetAsync(r.Org.Hr, $"{Root}/assignments?companyId={r.Org.Company}", Ct)).Json.GetProperty("items")[0];
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Org.Hr, $"{Root}/assignments/{row.GetProperty("id").GetGuid()}/end", new { rowVersion = row.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        var ended = await _h.GetAsync(r.Org.Hr, $"{Root}/assignments?companyId={r.Org.Company}&includeEnded=true", Ct);
        Assert.Equal((1, 0), (ended.Json.GetProperty("items").GetArrayLength(), ended.Json.GetProperty("numbers").GetArrayLength()));
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task S185_R_2216_R_2333_somebody_protected_who_left_blocks_no_new_rules_and_a_refusal_says_whose_number_is_in_the_way()
    {
        var r = await TrailRig.BareAsync(_h);
        var (stays, leaver, joins) = (r.Location.Employment, (await r.Org.HireAsync()).Employment, (await r.Org.HireAsync()).Employment);
        Task<Answer> Save(int basedOn, int days, params Guid[] guarded) => _h.PostAsync(r.Org.Hr, Root + "/policy", TrailRig.Rules(r.Org.Company, days, basedOn: basedOn, guarded: guarded), Ct);
        Task LeaveAsync(Guid id) => _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, id);
        async Task Protects(int version, params Guid[] who) => Assert.Equal(who.Order(), (await _h.ScalarAsync<Guid[]>(
            "select array_agg(m.employment_id) from hrm.trail_protected_members m join hrm.trail_policies p on p.id = m.policy_id where p.company_id = $1 and p.version_no = $2", Ct, r.Org.Company, version)).Order());

        await r.RulesAsync(TrailRig.Rules(r.Org.Company, guarded: [stays, leaver]));
        await LeaveAsync(leaver);

        // The rules can change with the list as it is, alone and with a second person; who has left stays protected.
        var alone = await Save(1, 29, stays, leaver);
        Assert.True(alone.Status == HttpStatusCode.Created, alone.Body);
        await Protects(2, stays, leaver);
        var held = await Save(2, 400, stays, leaver, joins);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        await LeaveAsync(joins); // newly protected, gone before the approval: left out, the change is not lost
        var approved = await r.ApproveAsync(r.Second, held.Json.GetProperty("requestId").GetGuid());
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        await Protects(3, stays, leaver);

        // Taking them off needs nobody else; putting somebody on who has left is refused, by number.
        Assert.Equal(HttpStatusCode.Created, (await Save(3, 400, stays)).Status);
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, leaver);
        var refused = await Save(4, 400, stays, leaver);
        Says(refused, HttpStatusCode.BadRequest, "errors.hrm.trail.employee_unknown");
        Assert.Equal([number], refused.Json.GetProperty("employees").EnumerateArray().Select(e => e.GetString()!));

        // Somebody who may not read the person learns that one is in the way, not who.
        await _h.AssignAsync(r.Location.ManagerUser, await _h.RoleAsync(Ct, ["hrm.trails.configure"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var blind = await _h.PostAsync(r.Location.ManagerUser, Root + "/policy", TrailRig.Rules(r.Org.Company, 400, basedOn: 4, guarded: [stays, leaver]), Ct);
        Says(blind, HttpStatusCode.BadRequest, "errors.hrm.trail.employee_unknown");
        Assert.Empty(blind.Json.GetProperty("employees").EnumerateArray());
        Assert.DoesNotContain(number, blind.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_199_R_1913_R_1930_to_R_1933_who_may_be_assigned_by_whom_and_from_when()
    {
        var r = await TrailRig.BareAsync(_h);
        var (employment, manager) = (r.Location.Employment, r.Location.ManagerEmployment);
        var day = await r.EarliestAsync();
        Assert.True(day > r.Org.Today);
        Task<Answer> Post(object body, Guid? user = null, string path = "") => _h.PostAsync(user ?? r.Org.Hr, Root + "/assignments" + path, body, Ct);
        Dictionary<string, object?> Target(string kind, string field, object value)
        {
            var body = r.Named(day, null);
            body.Remove("employmentIds");
            (body["targetKind"], body[field]) = (kind, value);
            return body;
        }

        static object Rule(params object[] conditions) => new { conditions };
        var permanent = new { attribute = "employee_type", @operator = "equals", values = new[] { "permanent" } };

        // One target of the company, a reason, two dates, the next working day at the earliest; never everybody.
        Says(await Post(r.Named(r.Org.Today, null, employment)), HttpStatusCode.BadRequest, "errors.hrm.trail.too_early");
        Says(await Post(r.Named(day, day, employment)), HttpStatusCode.BadRequest, "errors.hrm.trail.to_before_from");
        Says(await Post(r.Named(day, null, [])), HttpStatusCode.BadRequest, "errors.hrm.trail.target");
        Says(await Post(r.Named(day, null, Guid.NewGuid())), HttpStatusCode.BadRequest, "errors.hrm.trail.employee_unknown");
        Says(await Post(Target("rule", "rule", Rule())), HttpStatusCode.BadRequest, "errors.hrm.trail.rule_empty");
        Says(await Post(Target("unit", "orgUnitId", Guid.NewGuid())), HttpStatusCode.BadRequest, "errors.hrm.trail.unit_unknown");
        Says(await Post(Target("rule", "rule", Rule(new { attribute = "employee_type", @operator = "equals", values = new[] { "nobody_here" } }))), HttpStatusCode.BadRequest, "errors.hrm.trail.nobody");
        foreach (var (field, key) in new[] { ("reason", "errors.hrm.trail.reason_required"), ("validTo", "errors.hrm.trail.last_day_required") })
        {
            var body = r.Named(day, null, employment);
            body.Remove(field);
            Says(await Post(body), HttpStatusCode.BadRequest, key);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Post(r.Named(day, null, employment), r.Location.ManagerUser)).Status); // a line manager looks, never assigns

        // S1.92 (R-2335): somebody named who has left is named by number, as far as the maker may read them; an id nobody has stays unnamed.
        var left = (await r.Org.HireAsync()).Employment;
        var leftNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, left);
        await _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, left);
        foreach (var path in new[] { string.Empty, "/preview" })
        {
            var refused = await Post(r.Named(day, null, employment, left), null, path);
            Says(refused, HttpStatusCode.BadRequest, "errors.hrm.trail.employee_unknown");
            Assert.Equal([leftNo], refused.Json.GetProperty("employees").EnumerateArray().Select(e => e.GetString()!));
        }

        Assert.Empty((await Post(r.Named(day, null, employment, Guid.NewGuid()))).Json.GetProperty("employees").EnumerateArray());
        await _h.AssignAsync(r.Location.ManagerUser, await _h.RoleAsync(Ct, ["hrm.trails.assign"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var unseen = await Post(r.Named(day, null, left), r.Location.ManagerUser);
        Says(unseen, HttpStatusCode.BadRequest, "errors.hrm.trail.employee_unknown");
        Assert.DoesNotContain(leftNo, unseen.Body, StringComparison.Ordinal);

        // Nobody assigns themselves: by name, by rule or by unit.
        var (hrEmployment, hrUser) = await r.Org.HireAsync("hr_admin");
        Says(await Post(r.Named(day, null, hrEmployment), hrUser), HttpStatusCode.Forbidden, "errors.hrm.trail.own");
        Says(await Post(Target("rule", "rule", Rule(permanent)), hrUser), HttpStatusCode.Forbidden, "errors.hrm.trail.own");
        Says(await Post(Target("unit", "orgUnitId", r.Org.Place.OrgUnit), hrUser), HttpStatusCode.Forbidden, "errors.hrm.trail.own");

        // While the company has set no number, one person needs a second one too; an approver who is covered is refused; the maker never approves.
        var single = await Post(r.Named(day, null, employment));
        Assert.True(single.Status == HttpStatusCode.Accepted, single.Body);
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, guarded: manager));
        var both = await Post(r.Named(day, null, employment, hrEmployment, r.Location.Employment, manager));
        Assert.True(both.Status == HttpStatusCode.Accepted, both.Body);
        var request = both.Json.GetProperty("requestId").GetGuid();
        Says(await r.ApproveAsync(hrUser, request), HttpStatusCode.Forbidden, "errors.hrm.trail.own_approval");
        Assert.NotEqual(HttpStatusCode.OK, (await r.ApproveAsync(r.Org.Hr, request)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.trail_assignments where company_id = $1", r.Org.Company));
        var approved = await r.ApproveAsync(r.Second, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_assignments where company_id = $1 and people_count = 3 and created_by = $2 and approved_by = $3", r.Org.Company, r.Org.Hr, r.Second));

        // Two people alone (the company's number is 2) by somebody who has assigned nobody yet; the first maker has assigned three already (X1, R-3334). A protected one never alone, and the preview says so.
        Assert.Equal(HttpStatusCode.Accepted, (await Post(r.Named(day, null, employment, hrEmployment))).Status);
        Assert.Equal(HttpStatusCode.Created, (await Post(r.Named(day, null, employment, hrEmployment), r.Second)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Post(r.Named(day, null, manager))).Status);
        var preview = await Post(r.Named(day, null, manager), path: "/preview");
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal((1, true, true, false), (preview.Json.GetProperty("total").GetInt32(), preview.Json.GetProperty("needsSecondPerson").GetBoolean(), preview.Json.GetProperty("includesProtected").GetBoolean(),
            preview.Json.GetProperty("includesYou").GetBoolean()));

        // Approved after its first day: it starts on the next working day; after its last day: refused.
        var brief = await Post(r.Named(day, day.AddDays(1), manager));
        Assert.True(brief.Status == HttpStatusCode.Accepted, brief.Body);
        r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber, "10:00");
        var late = await r.ApproveAsync(r.Second, single.Json.GetProperty("requestId").GetGuid());
        Assert.True(late.Status == HttpStatusCode.OK, late.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_assignments where company_id = $1 and people_count = 1 and valid_from = $2", r.Org.Company, await r.EarliestAsync()));
        Says(await r.ApproveAsync(r.Second, brief.Json.GetProperty("requestId").GetGuid()), HttpStatusCode.BadRequest, "errors.hrm.trail.approval_too_late");
    }

    [Fact]
    public async Task CR_199_R_1930_R_1931_a_change_is_the_next_version_an_end_is_at_once_and_the_database_keeps_them_all()
    {
        var r = await TrailRig.CreateAsync(_h);
        var (id, next) = (r.Assignment, await r.EarliestAsync());
        Task<Answer> Change(Guid which, long version, params Guid[] who)
        {
            var body = r.Named(next, null, who);
            body["rowVersion"] = version;
            return _h.PostAsync(r.Org.Hr, $"{Root}/assignments/{which}/change", body, Ct);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await Change(id, 9, r.Location.ManagerEmployment)).Status);
        var changed = await Change(id, 1, r.Location.ManagerEmployment);
        Assert.True(changed.Status == HttpStatusCode.Created, changed.Body);
        Assert.Equal((id, 2), (changed.Json.GetProperty("seriesId").GetGuid(), changed.Json.GetProperty("versionNo").GetInt32()));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_assignments where id = $1 and valid_to = $2 and withdrawn_at is null", id, next));

        // Ending today: the running version ends at this instant, the planned one never starts.
        var second = changed.Json.GetProperty("id").GetGuid();
        var ended = await _h.PostAsync(r.Org.Hr, $"{Root}/assignments/{second}/end", new { rowVersion = 1 }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_assignments where id = $1 and withdrawn_at is not null", second));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.trail_assignments where id = $1 and ended_at = $2", id, _h.Clock.UtcNow));
        Assert.Empty((await _h.GetAsync(r.Org.Hr, $"{Root}/assignments?companyId={r.Org.Company}", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(2, (await _h.GetAsync(r.Org.Hr, $"{Root}/assignments?companyId={r.Org.Company}&includeEnded=true", Ct)).Json.GetProperty("items").GetArrayLength());

        // The database: never deleted, never rewritten, an end never taken back, never approved by its maker; the people named are append-only.
        Assert.Equal("ck_trail_assignments_rules", (await RefusedAsync("delete from hrm.trail_assignments where id = $1", id)).ConstraintName);
        Assert.Equal("ck_trail_assignments_rules", (await RefusedAsync("update hrm.trail_assignments set valid_from = valid_from - 30 where id = $1", id)).ConstraintName);
        Assert.Equal("ck_trail_assignments_rules", (await RefusedAsync("update hrm.trail_assignments set ended_at = null where id = $1", id)).ConstraintName);
        Assert.Equal("ck_trail_assignments_rules", (await RefusedAsync("update hrm.trail_assignments set approved_by = $2, approved_at = now() where id = $1", id, r.Second)).ConstraintName);
        Assert.Equal("ER001", (await RefusedAsync("update hrm.trail_assignment_members set employment_id = $2 where assignment_id = $1", id, r.Location.ManagerEmployment)).SqlState);
    }

    [Fact]
    public async Task CR_199_R_1936_a_person_accepts_declines_or_withdraws_and_a_newer_notice_or_wider_rules_ask_again()
    {
        var r = await TrailRig.CreateAsync(_h, accept: false);
        var me = r.Location.User;
        Task<Answer> Mine() => _h.GetAsync(me, $"{Root}/my?language=ur", Ct);
        Task<Answer> Decide(string decision, int version = 1) => _h.PostAsync(me, Root + "/my/decision", new { companyId = r.Org.Company, versionNo = version, language = "ur", decision }, Ct);

        var mine = await Mine();
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Equal((false, "not_answered", true, "ur"), (mine.Json.GetProperty("recorded").GetBoolean(), mine.Text("why"), mine.Json.GetProperty("assigned").GetBoolean(), mine.Json.GetProperty("notice").GetProperty("language").GetString()));
        Assert.Equal(30, mine.Json.GetProperty("rules").GetProperty("retentionDays").GetInt32());
        Says(await Decide("withdrawn"), HttpStatusCode.Conflict, "errors.hrm.trail.notice.nothing_to_withdraw");
        Says(await Decide("maybe"), HttpStatusCode.BadRequest, "errors.hrm.trail.notice.decision_invalid");
        Assert.Equal(HttpStatusCode.Created, (await Decide("declined")).Status);
        Assert.Equal("declined", (await Mine()).Text("why"));
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Created, (await Decide("accepted")).Status);
        Assert.True((await Mine()).Json.GetProperty("recorded").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Decide("accepted")).Status); // said twice is one answer
        Says(await Decide("declined"), HttpStatusCode.Conflict, "errors.hrm.trail.notice.withdraw_instead");

        // Stricter rules leave the consent as it is; wider ones ask for a new notice, and the new notice for a new answer.
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, retentionDays: 20, basedOn: 1));
        Assert.True((await Mine()).Json.GetProperty("recorded").GetBoolean());
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await r.RulesAsync(TrailRig.Rules(r.Org.Company, retentionDays: 40, basedOn: 2));
        Assert.Equal("off", (await Mine()).Text("why"));
        Assert.Equal("errors.hrm.trail.switch.notice_missing", (await _h.GetAsync(r.Org.Hr, $"{Root}/policy?companyId={r.Org.Company}", Ct)).Text("missing"));
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, await r.NoticeAsync());
        Assert.Equal("not_answered", (await Mine()).Text("why"));
        Says(await Decide("accepted"), HttpStatusCode.Conflict, "errors.hrm.trail.notice.not_current");
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Created, (await Decide("accepted", 2)).Status);

        // Taking consent back works whatever was published since, and HR sees counts and each person's word.
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await r.NoticeAsync();
        Assert.Equal(HttpStatusCode.Created, (await Decide("withdrawn", 2)).Status);
        var notices = await _h.GetAsync(r.Org.Hr, $"{Root}/notices?companyId={r.Org.Company}", Ct);
        Assert.Equal(1, notices.Json.GetProperty("versions").EnumerateArray().Single(v => v.GetProperty("versionNo").GetInt32() == 2).GetProperty("withdrawn").GetInt32());
        var people = await _h.GetAsync(r.Org.Hr, $"{Root}/people?companyId={r.Org.Company}", Ct);
        Assert.Equal("not_answered", people.Json.GetProperty("people").EnumerateArray().Single().GetProperty("state").GetString()); // the present notice has no answer yet

        // An answer is never changed; a published text never either.
        Assert.Equal("ER001", (await RefusedAsync("update hrm.trail_acknowledgements set decision = 'accepted' where employment_id = $1", r.Location.Employment)).SqlState);
        Assert.Equal("ck_trail_notices_rules", (await RefusedAsync("update hrm.trail_notices set body = 'changed' where company_id = $1 and version_no = 2", r.Org.Company)).ConstraintName);
    }
}
