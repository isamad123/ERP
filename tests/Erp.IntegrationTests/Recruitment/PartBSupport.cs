#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>A signed-in interviewer of a part b test: their employment and their user.</summary>
internal sealed record Interviewer(Guid Employment, Guid User);

/// <summary>
/// A company set up for recruitment part b (slice S1.66b tests): a recruiter, HR, two interviewers with their own sign-ins, a default pipeline of three stages (screening needs
/// the review resolved, interview needs a completed interview and every scorecard submitted, decision needs nothing), a scorecard template (skills weight 3, culture weight 1,
/// scale 1 to 5) and a published posting. Applications are made by SQL, as the careers page makes them, with the review waiting or not.
/// </summary>
internal sealed class PartBRig
{
    public const string Root = "/api/hrm/recruitment";

    public required AccessHarness H { get; init; }

    public Guid Company { get; init; }

    public Guid Recruiter { get; init; }

    public Guid Admin { get; init; }

    public Guid Hr { get; init; }

    public required Interviewer First { get; init; }

    public required Interviewer Second { get; init; }

    public required CareersPosting Posting { get; init; }

    public Guid Pipeline { get; init; }

    public Guid Screening { get; init; }

    public Guid Interview { get; init; }

    public Guid Decision { get; init; }

    public Guid Template { get; init; }

    public (Guid OrgUnit, Guid Branch) Place { get; init; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static async Task<PartBRig> CreateAsync(AccessHarness h, bool autoReject = false, bool blind = false)
    {
        h.Clock.Reset();
        var company = await h.CompanyAsync(Ct);
        var place = await EmploymentTestSupport.PlaceAsync(h, company, Ct);
        await h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, place.OrgUnit);
        var every = await h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        var hr = await h.UserAsync(Ct);
        await h.AssignAsync(hr, await h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, h.Today.AddDays(-1), null, Ct);
        var recruiter = await h.UserAsync(Ct, null, "recruiter");
        var admin = await h.UserAsync(Ct, null, "hr_admin");
        var today = h.Today;

        async Task<Interviewer> HireAsync()
        {
            var person = (Guid)(await h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
            var answer = await h.PostAsync(hr, "/api/hrm/employments", new
            {
                personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(today.AddYears(-1)),
                assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" },
            }, Ct);
            Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
            var employment = answer.Json.GetProperty("id").GetGuid();
            var user = await h.UserAsync(Ct, null, "employee");
            await h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
            return new Interviewer(employment, user);
        }

        var first = await HireAsync();
        var second = await HireAsync();
        await using var c = await h.OwnerAsync(ct: Ct);
        var posting = await CareersSupport.PostingAsync(c, company, Ct, "published", "Part b officer " + Guid.NewGuid().ToString("N")[..6]);
        if (blind)
        {
            await CareersSupport.SetAsync(c, "hrm.rec.blind_scoring", "true", Ct);
        }

        var code = "dflt" + Guid.NewGuid().ToString("N")[..6];
        var pipeline = await h.PostAsync(admin, Root + "/pipelines", new
        {
            companyId = company, code, name = new { en = "Default hiring" }, isDefault = true, autoRejectEnabled = autoReject,
            stages = new object[]
            {
                new { code = "screening", name = new { en = "Screening", ur = "جانچ" }, requiredActions = new[] { "review_resolved" }, notifyCandidate = true, message = new { en = "We are reviewing your application." } },
                new { code = "interview", name = new { en = "Interview" }, requiredActions = new[] { "interview_completed", "scorecards_submitted" }, autoReject = new { metric = "scorecard_average", op = "lt", value = 2, reasonCode = "below_threshold" } },
                new { code = "decision", name = new { en = "Decision" } },
            },
        }, Ct);
        Assert.True(pipeline.Status == HttpStatusCode.Created, pipeline.Body);
        var stages = pipeline.Json.GetProperty("stages");
        var template = await h.PostAsync(admin, Root + "/scorecard-templates", new
        {
            companyId = company, code = "tmpl" + Guid.NewGuid().ToString("N")[..6], name = new { en = "Interview card" }, scaleMin = 1, scaleMax = 5,
            competencies = new[] { new { code = "skills", weight = 3, label = new { en = "Skills" } }, new { code = "culture", weight = 1, label = new { en = "Culture" } } },
        }, Ct);
        Assert.True(template.Status == HttpStatusCode.Created, template.Body);
        return new PartBRig
        {
            H = h, Company = company, Recruiter = recruiter, Admin = admin, Hr = hr, First = first, Second = second, Posting = posting, Place = place,
            Pipeline = pipeline.Json.GetProperty("id").GetGuid(), Screening = stages[0].GetProperty("id").GetGuid(), Interview = stages[1].GetProperty("id").GetGuid(), Decision = stages[2].GetProperty("id").GetGuid(),
            Template = template.Json.GetProperty("id").GetGuid(),
        };
    }

    /// <summary>A candidate with an application to the posting (made by SQL as the careers page makes it); returns the application and the candidate.</summary>
    public async Task<(Guid Application, Guid Candidate, string Email)> ApplyAsync(bool review = false, string? phone = null, Guid? candidate = null, CareersPosting? posting = null)
    {
        var p = posting ?? Posting;
        await using var c = await H.OwnerAsync(ct: Ct);
        var email = "cand-" + Guid.NewGuid().ToString("N")[..10] + "@probe.test";
        var id = candidate ?? Guid.CreateVersion7();
        if (candidate is null)
        {
            await CareersSupport.ExecAsync(c, """
                insert into hrm.candidates (id, first_name, last_name, email, email_hash, phone, phone_hash, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, 'Ayesha', 'Khan', $2, $3, $4, $5, 'careers_page', now(), now(), $6, now(), $6, 1)
                """, Ct, id, email, Guid.NewGuid().ToByteArray(), (object?)phone ?? DBNull.Value, phone is null ? DBNull.Value : System.Text.Encoding.UTF8.GetBytes(phone), BaselineSeed.SystemUserId);
        }

        var application = Guid.CreateVersion7();
        await CareersSupport.ExecAsync(c, """
            insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, knockout, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, p.company_id, $2, p.id, p.requisition_id, p.org_unit_id, 'careers_page', now(), $3, '[]'::jsonb, 'active', now(), $4, now(), $4, 1 from hrm.job_postings p where p.id = $5
            """, Ct, application, id, review, BaselineSeed.SystemUserId, p.Posting);
        return (application, id, email);
    }

    public async Task<long> VersionAsync(string table, Guid id) => await H.ScalarAsync<long>($"select row_version from hrm.{table} where id = $1", Ct, id);

    /// <summary>Schedules an interview of the application that started two hours ago (so it can be completed) with the template and both interviewers on the panel.</summary>
    public async Task<Guid> InterviewAsync(Guid application, bool withTemplate = true, int minutesAgo = 120, params Guid[] panel)
    {
        var start = H.Clock.UtcNow.AddMinutes(-minutesAgo);
        var made = await H.PostAsync(Recruiter, $"{Root}/applications/{application}/interviews", new
        {
            startsAt = start, endsAt = start.AddHours(1), mode = "virtual", link = "https://meet.example.test/room",
            panel = panel.Length == 0 ? [First.Employment, Second.Employment] : panel, templateId = withTemplate ? Template : (Guid?)null,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    public async Task<Guid> CardOfAsync(Guid interview, Interviewer who) =>
        await H.ScalarAsync<Guid>("select id from hrm.scorecards where interview_id = $1 and interviewer_employment_id = $2", Ct, interview, who.Employment);

    /// <summary>Fills and submits a card as its interviewer: skills and culture ratings, a recommendation.</summary>
    public async Task<Answer> SubmitCardAsync(Interviewer who, Guid card, decimal skills = 4, decimal culture = 3, string recommendation = "yes")
    {
        var version = await VersionAsync("scorecards", card);
        return await H.PostAsync(who.User, $"{Root}/scorecards/{card}/submit", new
        {
            ratings = new object[] { new { competency = "skills", rating = skills, comment = "ok" }, new { competency = "culture", rating = culture } },
            comment = "Good", recommendation, rowVersion = version,
        }, Ct);
    }
}
