#pragma warning disable CA1861 // literal test data arrays, each used once
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Assessments, reference and background checks, resume suggestions, duplicates and the held merge through the real API, file store, scanner double and PostgreSQL (slice S1.66b
/// items 10, 13 and 14; FR-HRM-REC-04, REC-08, REC-09, BR-12): a check needs the candidate's consent first (and the database says so too), its result is restricted, a resume is
/// read only once clean and only suggests, duplicates are advice, a merge waits for a second person, moves the applications and never touches a consent row.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-09")]
public sealed class ChecksAndToolsTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string R = PartBRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_HRM_REC_09_a_check_needs_the_candidates_consent_first_the_database_refuses_it_too_and_a_withdrawal_stops_new_checks()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, candidate, _) = await rig.ApplyAsync();
        var contact = new { name = "Mr Referee", relationship = "Former manager", email = "referee@example.test", phone = "+92 300 7654321" };

        var without = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-checks", new { kind = "reference", contact }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, without.Status);
        Assert.Contains("errors.hrm.check.consent_missing", without.Body, StringComparison.Ordinal);
        await using var c = await _h.OwnerAsync(ct: Ct);
        var bySql = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, """
            insert into hrm.reference_checks (id, application_id, candidate_id, kind, consent_id, status, requested_at, created_at, created_by, updated_at, updated_by, row_version)
            values (gen_random_uuid(), $1, $2, 'reference', gen_random_uuid(), 'requested', now(), now(), $3, now(), $3, 1)
            """, Ct, application, candidate, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId));
        Assert.Equal("ck_reference_checks_rules", bySql.ConstraintName); // no consent of the candidate: the database refuses it as well

        var noNote = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-consents", new { action = "given" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noNote.Status);
        var consent = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-consents", new { action = "given", note = "Agreed by telephone on the day of the interview, noted by the recruiter" }, Ct);
        Assert.True(consent.Status == HttpStatusCode.Created, consent.Body);
        Assert.Equal("recruiter", await AccessHarness.ScalarAsync<string>(c, "select channel from hrm.candidate_consents where id = $1", Ct, consent.Json.GetProperty("id").GetGuid()));

        var made = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-checks", new { kind = "reference", contact }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var check = made.Json.GetProperty("id").GetGuid();
        // The person asked is sealed: no plain value of the contact is in the table.
        Assert.Equal(0, await AccessHarness.ScalarAsync<int>(c, "select position(convert_to('Mr Referee', 'UTF8') in subject_contact) from hrm.reference_checks where id = $1", Ct, check));
        var reveal = await _h.PostAsync(rig.Recruiter, $"{R}/reference-checks/{check}/contact/reveal", null, Ct);
        Assert.Equal("Mr Referee", reveal.Json.GetProperty("contact").GetProperty("name").GetString());
        Assert.True(await AccessHarness.ScalarAsync<long>(c, "select count(*) from aud.access_log where entity_id = $1 and entity_type = 'hrm.reference_checks'", Ct, check) >= 1);

        // The status moves forward; a result is needed to complete; a finished check never changes.
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(rig.Recruiter, $"{R}/reference-checks/{check}", new { status = "in_progress", rowVersion = await rig.VersionAsync("reference_checks", check) }, Ct)).Status);
        var noResult = await _h.PutAsync(rig.Recruiter, $"{R}/reference-checks/{check}", new { status = "completed", rowVersion = await rig.VersionAsync("reference_checks", check) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noResult.Status);
        var done = await _h.PutAsync(rig.Recruiter, $"{R}/reference-checks/{check}", new { status = "completed", result = "Confirmed the dates and recommends the candidate.", rowVersion = await rig.VersionAsync("reference_checks", check) }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(rig.Recruiter, $"{R}/reference-checks/{check}", new { status = "failed", result = "x", rowVersion = await rig.VersionAsync("reference_checks", check) }, Ct)).Status);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.reference_checks where id = $1", Ct, check));

        // The result is restricted: the recruiter reads it, a person without the result permission does not see it (nor can they list checks).
        var listed = await _h.GetAsync(rig.Recruiter, $"{R}/applications/{application}/reference-checks", Ct);
        Assert.Equal("Confirmed the dates and recommends the candidate.", listed.Json.GetProperty("items")[0].GetProperty("resultSummary").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.First.User, $"{R}/applications/{application}/reference-checks", Ct)).Status);

        // A withdrawal stops new checks (the database rule looks at the latest word of the candidate).
        _h.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-consents", new { action = "withdrawn", note = "The candidate wrote that they withdraw consent" }, Ct)).Status);
        var after = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-checks", new { kind = "background", contact }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, after.Status);
    }

    [Fact]
    public async Task FR_HRM_REC_08_an_assessment_is_recorded_and_a_connector_may_push_one_and_a_low_result_rejects_only_where_the_pipeline_says_so()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, _, _) = await rig.ApplyAsync();
        var bad = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/assessments", new { kind = "numeracy", provider = "Test lab", score = 12m, maxScore = 10m }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        var typed = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/assessments", new { kind = "numeracy", provider = "Test lab", score = 3m, maxScore = 10m, summary = "Slow but accurate" }, Ct);
        Assert.True(typed.Status == HttpStatusCode.Created, typed.Body);
        Assert.Equal("typed", typed.Json.GetProperty("source").GetString());
        Assert.False(typed.Json.GetProperty("autoRejected").GetBoolean()); // the pipeline did not switch automatic rejection on
        var list = await _h.GetAsync(rig.Recruiter, $"{R}/applications/{application}/assessments", Ct);
        Assert.Equal(3m, list.Json.GetProperty("items")[0].GetProperty("score").GetDecimal());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.First.User, $"{R}/applications/{application}/assessments", Ct)).Status);

        // The connector's scope is a permission an API key may hold (the manifest says so), and a holder may push; one without it may not.
        Assert.True(await _h.ScalarAsync<bool>("select is_api_client from iam.permissions where code = 'hrm.assessments.push'", Ct));
        var connector = await _h.UserAsync(Ct);
        await _h.AssignAsync(connector, await _h.RoleAsync(Ct, ["hrm.assessments.push"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var pushed = await _h.PostAsync(connector, $"{R}/assessments/push", new { applicationId = application, kind = "typing", provider = "Connector Co", score = 40m, maxScore = 100m }, Ct);
        Assert.True(pushed.Status == HttpStatusCode.Created, pushed.Body);
        Assert.Equal("connector", pushed.Json.GetProperty("source").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Recruiter, $"{R}/assessments/push", new { applicationId = application, kind = "typing", score = 1m, maxScore = 2m }, Ct)).Status);

        // With the pipeline's switch on and a rule on the first stage, the next low result rejects and the history names the rule.
        var pipeline = await _h.GetAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", Ct);
        var stages = pipeline.Json.GetProperty("stages").EnumerateArray().Select((s, i) => new
        {
            id = s.GetProperty("id").GetGuid(), code = s.GetProperty("code").GetString(), name = new { en = s.GetProperty("code").GetString() },
            requiredActions = s.GetProperty("requiredActions").EnumerateArray().Select(a => a.GetString()).ToArray(),
            autoReject = i == 0 ? (object?)new { metric = "assessment_score", op = "lt", value = 0.5, reasonCode = "below_threshold" } : null,
        }).ToArray();
        Assert.True((await _h.PutAsync(rig.Admin, $"{R}/pipelines/{rig.Pipeline}", new { autoRejectEnabled = true, stages, rowVersion = pipeline.Json.GetProperty("rowVersion").GetInt64() }, Ct)).Status == HttpStatusCode.OK);
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        var low = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/assessments", new { kind = "logic", score = 2m, maxScore = 10m }, Ct);
        Assert.True(low.Status == HttpStatusCode.Created, low.Body);
        Assert.True(low.Json.GetProperty("autoRejected").GetBoolean());
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, application));
        Assert.Equal(0.2m, JsonDocument.Parse(await _h.ScalarAsync<string>("select rule::text from hrm.application_stage_history where application_id = $1 and kind = 'auto_reject'", Ct, application)).RootElement.GetProperty("seen").GetDecimal());
    }

    [Fact]
    public async Task FR_HRM_REC_04_duplicates_are_advice_a_merge_waits_for_a_second_person_moves_the_applications_and_keeps_every_consent()
    {
        var rig = await PartBRig.CreateAsync(_h);
        const string phone = "+92 300 5550001";
        var (_, first, _) = await rig.ApplyAsync(phone: phone);
        await using var c = await _h.OwnerAsync(ct: Ct);
        var second2 = await CareersSupport.PostingAsync(c, rig.Company, Ct, "published", "Second posting " + Guid.NewGuid().ToString("N")[..6]);
        var (secondApplication, second, _) = await rig.ApplyAsync(phone: phone, posting: second2);
        await CareersSupport.ExecAsync(c, """
            insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, application_id, given_at, channel, created_at, created_by)
            values (gen_random_uuid(), $1, 'talent_pool', 'given', 'v1', $2, now(), 'careers_page', now(), $3)
            """, Ct, second, secondApplication, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);

        var dupes = await _h.GetAsync(rig.Recruiter, $"{R}/candidates/{first}/duplicates", Ct);
        Assert.True(dupes.Status == HttpStatusCode.OK, dupes.Body);
        Assert.Equal(second, dupes.Json.GetProperty("items")[0].GetProperty("candidateId").GetGuid());
        Assert.Equal("phone", dupes.Json.GetProperty("items")[0].GetProperty("reasons")[0].GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(await _h.UserAsync(Ct, null, "recruiter"), $"{R}/candidates/{Guid.NewGuid()}/duplicates", Ct)).Status);

        var preview = await _h.GetAsync(rig.Recruiter, $"{R}/candidate-merges/preview?sourceId={second}&targetId={first}", Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(1, preview.Json.GetProperty("applicationsToMove").GetInt32());
        Assert.Equal(1, preview.Json.GetProperty("consentsKept").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.GetAsync(rig.Recruiter, $"{R}/candidate-merges/preview?sourceId={first}&targetId={first}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.First.User, R + "/candidate-merges", new { sourceId = second, targetId = first, reason = "same person" }, Ct)).Status);

        var held = await _h.PostAsync(rig.Recruiter, R + "/candidate-merges", new { sourceId = second, targetId = first, reason = "Same phone and name" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, held.Status);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(second, await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where id = $1", Ct, secondApplication)); // nothing moved yet

        // The requester never decides it; a second person with the approval permission does, and it moves the applications only.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(rig.Recruiter, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(rig.Admin, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(first, await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where id = $1", Ct, secondApplication));
        Assert.Equal(first, await AccessHarness.ScalarAsync<Guid>(c, "select merged_into_id from hrm.candidates where id = $1", Ct, second));
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.candidate_consents where candidate_id = $1 and kind = 'talent_pool'", Ct, second)); // consent history stays where it was given
        var again = await _h.GetAsync(rig.Recruiter, $"{R}/candidate-merges/preview?sourceId={second}&targetId={first}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.Status); // the merged candidate has no application left in view

        // S1.100 (R-3143): the page of the candidate who stayed tells the consents of the merged row too, oldest first, and a withdrawal after them.
        await CareersSupport.ExecAsync(c, """
            insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, channel, created_at, created_by)
            values (gen_random_uuid(), $1, 'talent_pool', 'withdrawn', 'v2', now() + interval '1 minute', 'careers_page', now(), $2)
            """, Ct, first, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var detail = await _h.GetAsync(rig.Recruiter, $"{R}/candidates/{first}", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        var pool = detail.Json.GetProperty("consents").EnumerateArray().Where(x => x.GetProperty("kind").GetString() == "talent_pool").Select(x => x.GetProperty("action").GetString()).ToList();
        Assert.Equal(["given", "withdrawn"], pool);

        // Outside an approved merge the database still refuses to give an application another candidate.
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.applications set candidate_id = $2 where id = $1", Ct, secondApplication, second));
        Assert.Equal("ck_applications_rules", refused.ConstraintName);
    }

    /// <summary>A waiting merge is not decided by somebody who applied for a posting of either candidate (R-3959); another person decides it.</summary>
    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_04_FR_XM_32_X4_R3959_who_applied_for_a_posting_does_not_decide_a_merge_of_its_candidates()
    {
        var rig = await PartBRig.CreateAsync(_h);
        const string phone = "+92 300 5550009";
        var (_, target, _) = await rig.ApplyAsync(phone: phone);
        await using var c = await _h.OwnerAsync(ct: Ct);
        var other = await CareersSupport.PostingAsync(c, rig.Company, Ct, "published", "Other posting " + Guid.NewGuid().ToString("N")[..6]);
        var (moving, source, _) = await rig.ApplyAsync(phone: phone, posting: other);
        var held = await _h.PostAsync(rig.Recruiter, R + "/candidate-merges", new { sourceId = source, targetId = target, reason = "Same phone and name" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, held.Status);
        var request = held.Json.GetProperty("requestId").GetGuid();

        foreach (var posting in new[] { rig.Posting, other })
        {
            var applicant = await _h.UserAsync(Ct, null, "hr_admin");
            var employment = (Guid)(await _h.RowAsync("hrm.employments", rig.Company, new Dictionary<string, object?> { ["user_ref"] = applicant, ["status"] = "active" }, Ct))["id"]!;
            var (_, own, _) = await rig.ApplyAsync(posting: posting);
            await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, own, employment);
            foreach (var decision in new[] { "approve", "reject" })
            {
                var answer = await _h.PostAsync(applicant, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason = "TEST" }, Ct);
                Assert.True(answer.Status == HttpStatusCode.Forbidden, decision + ": " + answer.Body);
                Assert.Contains("errors.hrm.recruitment.own_posting", answer.Body, StringComparison.Ordinal);
            }
        }

        Assert.Equal(source, await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where id = $1", Ct, moving));
        var approved = await _h.PostAsync(rig.Admin, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(target, await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where id = $1", Ct, moving));
    }

    [Fact]
    public async Task FR_HRM_REC_04_two_candidates_who_applied_to_the_same_posting_are_not_merged()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (_, one, _) = await rig.ApplyAsync(phone: "+92 300 5550002");
        var (_, two, _) = await rig.ApplyAsync(phone: "+92 300 5550002");
        var refused = await _h.GetAsync(rig.Recruiter, $"{R}/candidate-merges/preview?sourceId={two}&targetId={one}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.candidate.merge_conflict", refused.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_REC_04_a_clean_resume_is_read_once_on_request_and_only_suggests_until_the_recruiter_confirms_named_fields()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using var c = await _h.OwnerAsync(ct: Ct);
        await CareersSupport.EnableAsync(c, Ct);
        await CareersSupport.SetAsync(c, "hrm.rec.parse_id_patterns", "[\"test_id=TEST-\\\\d{4}-\\\\d{5}\"]", Ct);
        var host = TenancyFixture.HostOf(_h.Code);
        var p = Posting(await CareersSupport.PostingAsync(c, rig.Company, Ct, "published", "Parse posting " + Guid.NewGuid().ToString("N")[..6]));
        var email = "parse-" + Guid.NewGuid().ToString("N")[..10] + "@example.test";
        var form = await CareersSupport.SendAsync(_h.App, host, HttpMethod.Get, $"{CareersSupport.Base}/postings/{p.PublicId}/form", ct: Ct);
        var token = form.Json.GetProperty("formToken").GetString()!;
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.Accepted, (await CareersSupport.SendAsync(_h.App, host, HttpMethod.Post, $"{CareersSupport.Base}/codes", new { email, purpose = "apply", @for = p.PublicId, formToken = token }, ct: Ct)).Status);
        var code = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct);
        var data = new
        {
            firstName = "Sana", lastName = "Malik", email, consentProcess = true, consentPool = false, noticeVersion = CareersSupport.NoticeVersion, code, formToken = token,
            answers = new Dictionary<string, object> { [p.Question.ToString()] = true },
        };
        var applied = await CareersSupport.SendAsync(_h.App, host, HttpMethod.Post, $"{CareersSupport.Base}/postings/{p.PublicId}/applications", content: CareersSupport.Form(data, ("resume", "cv.docx", Docx())), ct: Ct);
        Assert.True(applied.Status == HttpStatusCode.Accepted, applied.Body);
        var application = await AccessHarness.ScalarAsync<Guid>(c, "select id from hrm.applications where posting_id = $1", Ct, p.Posting);
        var candidate = await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where id = $1", Ct, application);

        // The parser reads the clean file; nothing of the candidate changes yet and the identifier is never in the answer.
        var parsed = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/parse", null, Ct);
        Assert.True(parsed.Status == HttpStatusCode.OK, parsed.Body);
        Assert.True(parsed.Json.GetProperty("textFound").GetBoolean());
        Assert.DoesNotContain("TEST-1234-56789", parsed.Body, StringComparison.Ordinal);
        Assert.Contains(parsed.Json.GetProperty("fields").EnumerateArray(), f => f.GetProperty("field").GetString() == "nationalId" && f.GetProperty("last4").GetString() == "6789");
        Assert.Equal(DBNull.Value, await AccessHarness.ScalarAsync<object>(c, "select national_id from hrm.candidates where id = $1", Ct, candidate)); // the applicant typed none

        var confirmed = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/parse/confirm", new { fields = new[] { "education", "skills", "nationalId" }, rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.True(confirmed.Status == HttpStatusCode.OK, confirmed.Body);
        var profile = JsonDocument.Parse(await AccessHarness.ScalarAsync<string>(c, "select profile::text from hrm.candidates where id = $1", Ct, candidate)).RootElement;
        Assert.Equal("BSc Physics", profile.GetProperty("education")[0].GetString());
        Assert.Equal("6789", await AccessHarness.ScalarAsync<string>(c, "select national_id_last4 from hrm.candidates where id = $1", Ct, candidate));
        var reveal = await _h.PostAsync(rig.Recruiter, $"{R}/candidates/{candidate}/national-id/reveal", null, Ct);
        Assert.Equal("TEST-1234-56789", reveal.Json.GetProperty("value").GetString());
        var again = await _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/parse/confirm", new { fields = new[] { "education" }, rowVersion = await rig.VersionAsync("applications", application) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status); // taken over already
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.First.User, $"{R}/applications/{application}/parse", null, Ct)).Status);
    }

    private static CareersPosting Posting(CareersPosting p) => p;

    private static byte[] Docx()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
                + "<w:p><w:r><w:t>Sana Malik</w:t></w:r></w:p><w:p><w:r><w:t>ID TEST-1234-56789</w:t></w:r></w:p>"
                + "<w:p><w:r><w:t>Education</w:t></w:r></w:p><w:p><w:r><w:t>BSc Physics</w:t></w:r></w:p>"
                + "<w:p><w:r><w:t>Skills</w:t></w:r></w:p><w:p><w:r><w:t>Statistics</w:t></w:r></w:p></w:body></w:document>");
        }

        return stream.ToArray();
    }

    private static Task ConsentAsync(Npgsql.NpgsqlConnection c, Guid candidate, string kind, string action, Guid? application, int seconds, string note = "") =>
        CareersSupport.ExecAsync(c, """
            insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, application_id, given_at, channel, note, created_at, created_by)
            values (gen_random_uuid(), $1, $2, $3, 'v1', $4, $7, 'recruiter', nullif($5, ''), now(), $6)
            """, Ct, candidate, kind, action, (object?)application ?? DBNull.Value, note, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId, new DateTimeOffset(2026, 1, 1, 0, 0, seconds, TimeSpan.Zero));

    private async Task<Guid> OfCompanyAsync(Guid company, string role)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleIdAsync(role, Ct), company, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    [Fact]
    public async Task S1100_R_3160_BR_12_FR_HRM_REC_12_a_consent_given_with_an_application_is_told_where_that_application_may_be_read()
    {
        var (here, there) = (await PartBRig.CreateAsync(_h), await PartBRig.CreateAsync(_h));
        var (first, candidate, _) = await here.ApplyAsync();
        var (second, _, _) = await there.ApplyAsync(candidate: candidate);
        await using var c = await _h.OwnerAsync(ct: Ct);
        await ConsentAsync(c, candidate, "process_application", "given", first, 1);
        await ConsentAsync(c, candidate, "process_application", "given", second, 2);
        await ConsentAsync(c, candidate, "talent_pool", "given", null, 3);
        await ConsentAsync(c, candidate, "reference_check", "given", second, 4, "THE-NOTE-OF-THE-OTHER");

        async Task<string[]> ToldAsync(Guid user)
        {
            var page = await _h.GetAsync(user, $"{R}/candidates/{candidate}", Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            return [.. page.Json.GetProperty("consents").EnumerateArray().Select(x => x.GetProperty("kind").GetString() + " " + x.GetProperty("action").GetString() + " " + x.GetProperty("givenAt").GetDateTimeOffset().Second)];
        }

        var one = await OfCompanyAsync(here.Company, "hr_admin");
        Assert.Equal(["process_application given 1", "talent_pool given 3"], await ToldAsync(one));
        Assert.Equal(["process_application given 2", "talent_pool given 3", "reference_check given 4"], await ToldAsync(await OfCompanyAsync(there.Company, "hr_admin")));
        Assert.Equal(4, (await ToldAsync(here.Admin)).Length);

        // The decision about reference checks is the person's and counts; what the other company noted about it is not told.
        var checks = await _h.GetAsync(one, $"{R}/applications/{first}/reference-checks", Ct);
        Assert.True(checks.Status == HttpStatusCode.OK, checks.Body);
        Assert.Equal("given", checks.Json.GetProperty("consent").GetProperty("action").GetString());
        Assert.DoesNotContain("THE-NOTE-OF-THE-OTHER", checks.Body, StringComparison.Ordinal);
        Assert.Contains("THE-NOTE-OF-THE-OTHER", (await _h.GetAsync(there.Admin, $"{R}/applications/{second}/reference-checks", Ct)).Body, StringComparison.Ordinal);

        // A withdrawal ends every earlier consent of its kind, so it is told wherever it was recorded.
        await ConsentAsync(c, candidate, "talent_pool", "withdrawn", second, 5);
        Assert.Equal(["process_application given 1", "talent_pool given 3", "talent_pool withdrawn 5"], await ToldAsync(one));
    }

    [Fact]
    public async Task S1100_R_3162_BR_12_FR_HRM_REC_09_the_latest_decision_of_all_rows_of_a_merged_person_counts_here_and_in_the_database()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var (application, kept, _) = await rig.ApplyAsync();
        var (_, merged, _) = await rig.ApplyAsync();
        var (_, stranger, _) = await rig.ApplyAsync();
        await using var c = await _h.OwnerAsync(ct: Ct);
        await _h.ExecAsync("update hrm.candidates set merged_into_id = $2 where id = $1", Ct, merged, kept);
        var contact = new { name = "Mr Referee", relationship = "Former manager", email = "referee@example.test", phone = "+92 300 7654321" };
        Task<Identity.Answer> AskAsync(object body) => _h.PostAsync(rig.Recruiter, $"{R}/applications/{application}/reference-checks", body, Ct);
        async Task<string?> SqlAsync(Guid consentOf)
        {
            try
            {
                await AccessHarness.ExecAsync(c, """
                    insert into hrm.reference_checks (id, application_id, candidate_id, kind, consent_id, status, requested_at, created_at, created_by, updated_at, updated_by, row_version)
                    select gen_random_uuid(), $1, $2, 'reference', (select id from hrm.candidate_consents where candidate_id = $3 and kind = 'reference_check' and action = 'given' order by given_at desc limit 1), 'requested', now(), now(), $4, now(), $4, 1
                    """, Ct, application, kept, consentOf, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
                return null;
            }
            catch (Npgsql.PostgresException e)
            {
                return e.ConstraintName;
            }
        }

        // Given before the merge by the row that was merged: it is the person's.
        await ConsentAsync(c, merged, "reference_check", "given", null, 1);
        await ConsentAsync(c, stranger, "reference_check", "given", null, 9);
        Assert.Equal("ck_reference_checks_rules", await SqlAsync(stranger)); // somebody else's never counts
        var made = await AskAsync(new { kind = "reference", contact });
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Null(await SqlAsync(merged));

        // The kept row agreed later, and the merged one had withdrawn after that: the latest word is no.
        await ConsentAsync(c, kept, "reference_check", "given", null, 2);
        var named = await _h.ScalarAsync<Guid>("select id from hrm.candidate_consents where candidate_id = $1 and action = 'given'", Ct, kept);
        await ConsentAsync(c, merged, "reference_check", "withdrawn", null, 3);
        var refused = await AskAsync(new { kind = "background", contact });
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.check.consent_missing"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await AskAsync(new { kind = "background", contact, consentId = named })).Status); // naming the older consent does not help
        Assert.Equal("ck_reference_checks_rules", await SqlAsync(kept));
        Assert.Equal("withdrawn", (await _h.GetAsync(rig.Recruiter, $"{R}/applications/{application}/reference-checks", Ct)).Json.GetProperty("consent").GetProperty("action").GetString());
    }
}
