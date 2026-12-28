#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Internal postings for employees through the real API and PostgreSQL (slice S1.66d item 22; FR-HRM-REC-15, MOB-110, MOB-111): an internal posting is listed to the employees of its company
/// only and never on the public careers page, an application fills itself from the person's own record and becomes a candidate linked to the employment, consent and the notice version
/// are required, a second application is refused, an employee can follow and withdraw only their own, and the line manager hears of it only while the setting is on.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-15")]
public sealed partial class InternalJobTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Me = "/api/hrm/me";
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Setup(PartBRig Rig, Guid Employee, Guid EmployeeEmployment, string Email, CareersPosting Posting);

    /// <summary>A company, an employee with a sign-in and a work e-mail address, and a published internal posting of the company.</summary>
    private async Task<Setup> SetUpAsync(bool email = true)
    {
        var rig = await PartBRig.CreateAsync(_h);
        CareersPosting posting;
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.EnableAsync(o, Ct);
            await CareersSupport.SetAsync(o, "hrm.rec.internal_notify_manager", "false", Ct);
            posting = await CareersSupport.PostingAsync(o, rig.Company, Ct, "published", "Internal " + Guid.NewGuid().ToString("N")[..6]);
            await CareersSupport.ExecAsync(o, "update hrm.job_postings set internal_only = true, description = '<p>Inside only</p><script>alert(1)</script>' where id = $1", Ct, posting.Posting);
        }

        var address = "emp-" + Guid.NewGuid().ToString("N")[..10] + "@company.test";
        if (email)
        {
            var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, rig.First.Employment);
            await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = "email_work", ["value"] = address, ["is_primary"] = true }, Ct);
        }

        return new Setup(rig, rig.First.User, rig.First.Employment, address, posting);
    }

    private static object Apply(bool consent = true, string? version = CareersSupport.NoticeVersion, object? answers = null) => new { noticeVersion = version, consent, answers };

    [Fact]
    public async Task FR_HRM_REC_15_an_internal_posting_is_listed_to_employees_of_its_company_and_never_to_the_public()
    {
        var s = await SetUpAsync();
        var list = await _h.GetAsync(s.Employee, $"{Me}/internal-jobs", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var row = list.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == s.Posting.Posting);
        Assert.False(row.GetProperty("applied").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, JsonNullKind(row, "applicationId"));

        // The detail carries the sanitised text, the questions that can be answered here and the notice version to consent to.
        var detail = await _h.GetAsync(s.Employee, $"{Me}/internal-jobs/{s.Posting.Posting}", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        Assert.Contains("Inside only", detail.Json.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("script", detail.Json.GetProperty("description").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CareersSupport.NoticeVersion, detail.Json.GetProperty("noticeVersion").GetString());
        Assert.Contains("TEST notice", detail.Json.GetProperty("notice").GetProperty("en").GetString(), StringComparison.Ordinal); // S1.95 (R-3002): the text they agree to
        Assert.NotEqual(string.Empty, detail.Json.GetProperty("notice").GetProperty("ur").GetString());
        Assert.Equal(1, detail.Json.GetProperty("questions").GetArrayLength());

        // The public careers page knows nothing of it: not in the list, and its own address answers "not found".
        var publicList = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/postings");
        Assert.DoesNotContain(s.Posting.PublicId, publicList.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/postings/{s.Posting.PublicId}")).Status);

        // A user with no employment sees none, and the posting is the same "not found" as an unknown one.
        var outsider = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(0, (await _h.GetAsync(outsider, $"{Me}/internal-jobs", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(outsider, $"{Me}/internal-jobs/{s.Posting.Posting}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(s.Employee, $"{Me}/internal-jobs/{Guid.NewGuid()}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct), $"{Me}/internal-jobs", Ct)).Status); // no permission, no list
    }

    private static System.Text.Json.JsonValueKind JsonNullKind(System.Text.Json.JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind : System.Text.Json.JsonValueKind.Null;

    [Fact]
    public async Task FR_HRM_REC_15_an_application_fills_itself_from_the_persons_record_and_links_the_candidate_to_the_employment()
    {
        var s = await SetUpAsync();
        var question = s.Posting.Question;
        var url = $"{Me}/internal-jobs/{s.Posting.Posting}/apply";

        // Consent, the notice version and the required answer are all asked for.
        Assert.Equal("consent", (await _h.PostAsync(s.Employee, url, Apply(consent: false, answers: new[] { new { questionId = question, value = true } }), Ct)).Json.GetProperty("errors").EnumerateObject().Single().Name);
        var other = await _h.PostAsync(s.Employee, url, Apply(version: "old", answers: new[] { new { questionId = question, value = true } }), Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.internal.notice_version"), (other.Status, other.Json.GetProperty("title").GetString()));
        Assert.StartsWith("answers.", (await _h.PostAsync(s.Employee, url, Apply(), Ct)).Json.GetProperty("errors").EnumerateObject().Single().Name, StringComparison.Ordinal);
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.candidates where email = $1", Ct, s.Email));

        var made = await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = question, value = true } }), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var application = made.Json.GetProperty("id").GetGuid();
        Assert.Equal("internal", await _h.ScalarAsync<string>("select source from hrm.applications where id = $1", Ct, application));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));
        Assert.False(await _h.ScalarAsync<bool>("select review_needed from hrm.applications where id = $1", Ct, application));
        Assert.Equal(s.EmployeeEmployment, await _h.ScalarAsync<Guid>("select c.employment_id from hrm.candidates c join hrm.applications a on a.candidate_id = c.id where a.id = $1", Ct, application));
        Assert.Equal(s.Email, await _h.ScalarAsync<string>("select c.email from hrm.candidates c join hrm.applications a on a.candidate_id = c.id where a.id = $1", Ct, application));
        Assert.Equal("internal", await _h.ScalarAsync<string>("select c.source from hrm.candidates c join hrm.applications a on a.candidate_id = c.id where a.id = $1", Ct, application));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.candidate_consents k join hrm.applications a on a.candidate_id = k.candidate_id where a.id = $1 and k.kind = 'process_application' and k.notice_version = $2 and k.channel = 'internal'", Ct, application, CareersSupport.NoticeVersion));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.application_answers where application_id = $1 and question_id = $2", Ct, application, question));

        // A second application to the same posting is refused, and the employee follows it in their own list.
        Assert.Equal("errors.hrm.internal.already_applied", (await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = question, value = true } }), Ct)).Json.GetProperty("title").GetString());
        var mine = await _h.GetAsync(s.Employee, $"{Me}/internal-applications", Ct);
        Assert.Equal(application, mine.Json.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.True((await _h.GetAsync(s.Employee, $"{Me}/internal-jobs", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == s.Posting.Posting).GetProperty("applied").GetBoolean());

        // The recruiter works it like any other application (the same store).
        var staff = await _h.GetAsync(s.Rig.Recruiter, $"{Staff}/applications/{application}", Ct);
        Assert.True(staff.Status == HttpStatusCode.OK, staff.Body);
        Assert.Equal("internal", staff.Json.GetProperty("source").GetString());
    }

    [Fact]
    public async Task FR_HRM_REC_15_a_failing_knockout_waits_for_review_and_an_employee_withdraws_only_their_own_application()
    {
        var s = await SetUpAsync();
        var made = await _h.PostAsync(s.Employee, $"{Me}/internal-jobs/{s.Posting.Posting}/apply", Apply(answers: new[] { new { questionId = s.Posting.Question, value = false } }), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var application = made.Json.GetProperty("id").GetGuid();
        Assert.True(await _h.ScalarAsync<bool>("select review_needed from hrm.applications where id = $1", Ct, application)); // a knockout routes to a person's review, it never rejects
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));

        var other = s.Rig.Second.User;
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other, $"{Me}/internal-applications/{application}/withdraw", new { }, Ct)).Status); // another person's application is none
        Assert.Equal(0, (await _h.GetAsync(other, $"{Me}/internal-applications", Ct)).Json.GetProperty("items").GetArrayLength());
        var withdrawn = await _h.PostAsync(s.Employee, $"{Me}/internal-applications/{application}/withdraw", new { }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal("withdrawn", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.application_stage_history where application_id = $1 and kind = 'withdraw'", Ct, application));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Employee, $"{Me}/internal-applications/{application}/withdraw", new { }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_15_without_a_work_address_the_application_is_refused_and_a_closed_posting_takes_none()
    {
        var s = await SetUpAsync(email: false);
        var url = $"{Me}/internal-jobs/{s.Posting.Posting}/apply";
        var refused = await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.internal.no_email", refused.Json.GetProperty("title").GetString());

        await _h.ExecAsync("update hrm.job_postings set status = 'closed', closed_at = now() where id = $1", Ct, s.Posting.Posting);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(s.Employee, url, Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(s.Employee, $"{Me}/internal-jobs/{s.Posting.Posting}", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_15_the_line_manager_is_told_only_while_the_setting_is_on()
    {
        var s = await SetUpAsync();
        var manager = s.Rig.Second.Employment;
        await _h.ExecAsync("update hrm.employment_assignments set manager_employment_id = $1 where employment_id = $2", Ct, manager, s.EmployeeEmployment);
        var body = Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } });
        var first = await _h.PostAsync(s.Employee, $"{Me}/internal-jobs/{s.Posting.Posting}/apply", body, Ct);
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.outbox_messages where event_type = 'hrm.rec.internal_application' and aggregate_id = $1", Ct, first.Json.GetProperty("id").GetGuid())); // off by default

        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.rec.internal_notify_manager", "true", Ct);
        }

        var second = await CreateSecondPostingAsync(s);
        var told = await _h.PostAsync(s.Employee, $"{Me}/internal-jobs/{second.Posting}/apply", Apply(answers: new[] { new { questionId = second.Question, value = true } }), Ct);
        Assert.True(told.Status == HttpStatusCode.Created, told.Body);
        var payload = await OwnerScalarAsync<string>(_h, "select payload::text from hrm.outbox_messages where event_type = 'hrm.rec.internal_application' and aggregate_id = $1", told.Json.GetProperty("id").GetGuid());
        Assert.Contains(s.Rig.Second.User.ToString(), payload, StringComparison.Ordinal); // the manager's user
        Assert.DoesNotContain(s.Email, payload, StringComparison.Ordinal); // no address, no name
        await using var reset = await OwnerAsync(_h);
        await CareersSupport.SetAsync(reset, "hrm.rec.internal_notify_manager", "false", Ct);
    }

    /// <summary>S1.95 (review R-3002): a notice changed while the form was open is refused with its own words, nothing is recorded, and a notice nobody can read is not a notice.</summary>
    [Fact]
    public async Task FR_HRM_REC_15_S195_consent_counts_for_the_notice_in_force_only_and_a_notice_without_a_text_takes_no_application()
    {
        var s = await SetUpAsync();
        var job = $"{Me}/internal-jobs/{s.Posting.Posting}";
        var body = Apply(answers: new[] { new { questionId = s.Posting.Question, value = true } });
        try
        {
            await using (var o = await OwnerAsync(_h))
            {
                await CareersSupport.SetAsync(o, "hrm.rec.privacy_notice_version", "\"later-notice\"", Ct);
                await CareersSupport.SetAsync(o, "hrm.rec.privacy_notice_en", "\"Later text\"", Ct);
                await CareersSupport.SetAsync(o, "hrm.rec.privacy_notice_ur", "\"\"", Ct);
            }

            var refused = await _h.PostAsync(s.Employee, job + "/apply", body, Ct);
            Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.internal.notice_version"), (refused.Status, refused.Json.GetProperty("title").GetString()));
            Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.applications where posting_id = $1", Ct, s.Posting.Posting));
            var now = (await _h.GetAsync(s.Employee, job, Ct)).Json;
            Assert.Equal(("later-notice", "Later text"), (now.GetProperty("noticeVersion").GetString(), now.GetProperty("notice").GetProperty("en").GetString()));
            Assert.False(now.GetProperty("notice").TryGetProperty("ur", out _));

            await using (var o = await OwnerAsync(_h))
            {
                await CareersSupport.SetAsync(o, "hrm.rec.privacy_notice_en", "\"\"", Ct);
            }

            var unreadable = (await _h.GetAsync(s.Employee, job, Ct)).Json;
            Assert.Equal(System.Text.Json.JsonValueKind.Null, JsonNullKind(unreadable, "noticeVersion"));
            Assert.Equal(System.Text.Json.JsonValueKind.Null, JsonNullKind(unreadable, "notice"));
            var unpublished = await _h.PostAsync(s.Employee, job + "/apply", Apply(version: "later-notice", answers: new[] { new { questionId = s.Posting.Question, value = true } }), Ct);
            Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.internal.notice_not_set"), (unpublished.Status, unpublished.Json.GetProperty("title").GetString()));
        }
        finally
        {
            await using var reset = await OwnerAsync(_h);
            await CareersSupport.EnableAsync(reset, Ct);
        }

        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(s.Employee, job + "/apply", body, Ct)).Status);
    }

    private async Task<CareersPosting> CreateSecondPostingAsync(Setup s)
    {
        await using var o = await OwnerAsync(_h);
        var posting = await CareersSupport.PostingAsync(o, s.Rig.Company, Ct, "published", "Internal two " + Guid.NewGuid().ToString("N")[..6]);
        await CareersSupport.ExecAsync(o, "update hrm.job_postings set internal_only = true where id = $1", Ct, posting.Posting);
        return posting;
    }
}
