#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.Performance;

/// <summary>A person of a review test: their employment and their sign-in.</summary>
internal sealed record ReviewPerson(Guid Employment, Guid User);

/// <summary>
/// A company with a review cycle in progress (slice S1.49b tests): a boss, their manager, the employee reviewed (all in unit A, so all three are participants), peers in unit B who are
/// not participants themselves, HR, two HR approvers and a tenant administrator. The appraisal form asks the employee for notes and the manager for two weighted competencies (3 and 1) and a free comment;
/// peers, skip-level and manager answer the manager sections. Company dates come from the Asia/Karachi harness clock.
/// </summary>
internal sealed class ReviewRig
{
    public const string P = "/api/hrm/performance";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    public required AccessHarness H { get; init; }

    public Guid Company { get; init; }

    public Guid Hr { get; init; }

    public Guid Approver { get; init; }

    public Guid Admin { get; init; }

    public Guid Form { get; init; }

    public Guid Cycle { get; init; }

    public required ReviewPerson Boss { get; init; }

    public required ReviewPerson Manager { get; init; }

    public required ReviewPerson Subject { get; init; }

    public required IReadOnlyList<ReviewPerson> Peers { get; init; }

    public (Guid OrgUnit, Guid Branch) PlaceB { get; init; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(H.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>Makes the company, the people, a published form and an opened cycle moved to "in progress"; <paramref name="reviewTypes"/> are the cycle's types, <paramref name="minRespondents"/> the setting (0 leaves it unset).</summary>
    public static async Task<ReviewRig> CreateAsync(AccessHarness h, int peers, int minRespondents, string[]? reviewTypes = null)
    {
        h.Clock.Reset();
        var company = await h.CompanyAsync(Ct);
        var hr = await h.UserAsync(Ct);
        var every = await h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await h.AssignAsync(hr, await h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, h.Today.AddDays(-1), null, Ct);
        var approver = await h.UserAsync(Ct, null, "hr_admin");
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var placeA = await h.PlaceAsync(company, Ct);
        var placeB = await h.PlaceAsync(company, Ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(h.Clock.UtcNow, Karachi).DateTime);

        async Task<ReviewPerson> HireAsync((Guid OrgUnit, Guid Branch) place, Guid? manager, string role)
        {
            var person = (Guid)(await h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
            var answer = await h.PostAsync(hr, "/api/hrm/employments", new
            {
                personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(today.AddYears(-1)),
                assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", managerEmploymentId = manager },
            }, Ct);
            Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
            var employment = answer.Json.GetProperty("id").GetGuid();
            var user = await h.UserAsync(Ct, null, role);
            await h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
            return new ReviewPerson(employment, user);
        }

        var boss = await HireAsync(placeA, null, "line_manager");
        var manager = await HireAsync(placeA, boss.Employment, "line_manager");
        var subject = await HireAsync(placeA, manager.Employment, "employee");
        var raters = new List<ReviewPerson>();
        for (var i = 0; i < peers; i++)
        {
            raters.Add(await HireAsync(placeB, null, "employee"));
        }

        var form = await FormAsync(h, hr, company);
        if (minRespondents > 0)
        {
            var set = await h.PutAsync(admin, "/api/cfg/settings/hrm.prf.min_respondents", new { layer = "company", scopeId = company, value = minRespondents, reason = "test" }, Ct);
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        }

        var types = reviewTypes ?? ["self", "manager", "skip_level", "peer"];
        var made = await h.PostAsync(hr, P + "/cycles", new
        {
            companyId = company, name = Code("FY"), cycleType = "annual", periodStart = Iso(today.AddDays(-10)), periodEnd = Iso(today.AddDays(350)), formId = form,
            eligibilityRule = new { conditions = new[] { new { attribute = "unit", @operator = "in", values = new[] { placeA.OrgUnit } } } },
            phases = new Dictionary<string, string>
            {
                ["goal_setting"] = Iso(today.AddDays(20)), ["self_review"] = Iso(today.AddDays(300)), ["manager_review"] = Iso(today.AddDays(320)),
                ["calibration_input"] = Iso(today.AddDays(330)), ["sign_off"] = Iso(today.AddDays(345)),
            },
            reviewTypes = types,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var cycle = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync(hr, $"{P}/cycles/{cycle}/participants/generate", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(hr, $"{P}/cycles/{cycle}/open", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(hr, $"{P}/cycles/{cycle}/advance", new { }, Ct)).Status);
        var rig = new ReviewRig { H = h, Company = company, Hr = hr, Approver = approver, Admin = admin, Form = form, Cycle = cycle, Boss = boss, Manager = manager, Subject = subject, Peers = raters, PlaceB = placeB };
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(hr, $"{P}/cycles/{cycle}/assignments/generate", new { }, Ct)).Status);
        return rig;
    }

    private static async Task<Guid> FormAsync(AccessHarness h, Guid hr, Guid company)
    {
        var created = await h.PostAsync(hr, "/api/hrm/forms", new { companyId = company, code = Code("APP"), nameI18n = new { en = "Annual appraisal", ur = "سالانہ جائزہ" }, purpose = "appraisal" }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var id = created.Json.GetProperty("id").GetGuid();
        var detail = await h.GetAsync(hr, $"/api/hrm/forms/{id}/detail", Ct);
        var draft = detail.Json.GetProperty("versions").EnumerateArray().Single(v => v.GetProperty("status").GetString() == "draft");
        var schema = new
        {
            scales = new[] { new { code = "five", name = new { en = "Five points", ur = "پانچ درجے" }, min = 1, max = 5 } },
            blocks = new object[]
            {
                new { id = "s_self", kind = "section", label = new { en = "Self assessment", ur = "اپنا جائزہ" }, access = new[] { "employee" } },
                new { id = "self_notes", kind = "long_text", label = new { en = "Your notes", ur = "آپ کے نوٹس" }, mandatory = true },
                new { id = "s_mgr", kind = "section", label = new { en = "Assessment", ur = "جائزہ" }, access = new[] { "manager" } },
                new { id = "c_quality", kind = "competency", label = new { en = "Quality of work", ur = "کام کا معیار" }, scale = "five", weight = 3, mandatory = true },
                new { id = "c_team", kind = "competency", label = new { en = "Teamwork", ur = "ٹیم ورک" }, scale = "five", weight = 1, mandatory = true },
                new { id = "feedback", kind = "long_text", label = new { en = "Feedback", ur = "رائے" } },
            },
        };
        var saved = await h.PutAsync(hr, $"/api/hrm/form-versions/{draft.GetProperty("id").GetGuid()}/schema", new { schema, rowVersion = draft.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        var published = await h.PostAsync(hr, $"/api/hrm/form-versions/{draft.GetProperty("id").GetGuid()}/publish", null, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        return id;
    }

    public Task<Guid> ParticipantOfAsync(ReviewPerson person) =>
        H.ScalarAsync<Guid>("select id from hrm.review_participants where cycle_id = $1 and employment_id = $2", Ct, Cycle, person.Employment);

    public Task<Guid> AssignmentAsync(Guid participant, string type, ReviewPerson reviewer) =>
        H.ScalarAsync<Guid>("select id from hrm.review_assignments where participant_id = $1 and review_type = $2 and reviewer_employment_id = $3", Ct, participant, type, reviewer.Employment);

    /// <summary>HR puts a peer on a person's review (approved at once).</summary>
    public async Task<Guid> AddPeerAsync(Guid participant, ReviewPerson peer, string type = "peer")
    {
        var added = await H.PostAsync(Hr, $"{P}/participants/{participant}/assignments", new { reviewType = type, reviewerEmploymentId = peer.Employment }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        return added.Json.GetProperty("id").GetGuid();
    }

    public static object ManagerAnswers(int quality, int team, string? feedback = null) => new { c_quality = new { rating = quality }, c_team = new { rating = team }, feedback };

    /// <summary>The rater opens the form, saves the answers and submits.</summary>
    public async Task<Answer> AnswerAsync(ReviewPerson rater, Guid assignment, object answers, bool submit = true)
    {
        var form = await H.GetAsync(rater.User, $"{P}/assignments/{assignment}/form", Ct);
        Assert.True(form.Status == HttpStatusCode.OK, form.Body);
        var saved = await H.PutAsync(rater.User, $"{P}/assignments/{assignment}/answers", new { answers, rowVersion = form.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        return submit ? await H.PostAsync(rater.User, $"{P}/assignments/{assignment}/submit", new { }, Ct) : saved;
    }

    /// <summary>Peers are asked together and then answer with the given quality ratings (teamwork 3, a comment per peer): once a combined result is shown, nobody else can be asked (R-3557).</summary>
    public async Task<List<Guid>> PeersAnswerAsync(Guid participant, IReadOnlyList<int> ratings, string commentPrefix = "Peer comment")
    {
        var assignments = new List<Guid>();
        for (var i = 0; i < ratings.Count; i++)
        {
            assignments.Add(await AddPeerAsync(participant, Peers[i]));
        }

        for (var i = 0; i < ratings.Count; i++)
        {
            var done = await AnswerAsync(Peers[i], assignments[i], ManagerAnswers(ratings[i], 3, $"{commentPrefix} {i + 1}"));
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        }

        return assignments;
    }

    /// <summary>Self, manager and skip-level reviews are answered and the manager asks for the sign-off; HR's approver approves it. Returns the instance's task approval answer.</summary>
    public async Task<Answer> SignedOffAsync(Guid participant, int quality = 4, int team = 5)
    {
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(Subject, await AssignmentAsync(participant, "self", Subject), new { self_notes = "I did well" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(Manager, await AssignmentAsync(participant, "manager", Manager), ManagerAnswers(quality, team, "Solid"))).Status);
        var requested = await H.PostAsync(Manager.User, $"{P}/participants/{participant}/signoff-request", new { }, Ct);
        Assert.True(requested.Status == HttpStatusCode.Accepted, requested.Body);
        var task = await H.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending' order by t.created_at limit 1", Ct, participant);
        var approved = await H.PostAsync(Approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        return approved;
    }

    public static decimal Num(JsonElement e) => e.GetDecimal();
}
