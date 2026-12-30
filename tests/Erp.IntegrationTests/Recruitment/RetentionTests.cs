#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Infrastructure;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Npgsql;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Retention and erasure of candidate data through the real worker job, API and PostgreSQL (slice S1.66c Build item 20; BR-12; FR-HRM-REC-04): a candidate who was not hired is
/// anonymised once the posting has been closed for the retention period (never fewer than 30 days) unless a talent-pool consent is in force; names, contacts, answers, links,
/// comments, summaries and the offers' personal text are cleared and the files destroyed; consents, scores and the application's status stay; a file on legal hold or a hire stops
/// the erasure; the candidate and a privacy officer can erase on request, and an open offer stops it.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "BR-12")]
public sealed partial class RetentionTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await using var o = await OwnerAsync(_h);
        await CareersSupport.SetAsync(o, "hrm.rec.retention_days_after_close", "0", Ct); // not set: the 30-day floor
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Closed(Guid Application, Guid Candidate, string Email, CareersPosting Posting, Guid File);

    /// <summary>A rejected application on a posting closed <paramref name="daysAgo"/> days ago, with data in every table retention clears.</summary>
    private async Task<Closed> ClosedAsync(PartBRig rig, int daysAgo, bool hold = false)
    {
        CareersPosting posting;
        await using (var c = await OwnerAsync(_h))
        {
            posting = await CareersSupport.PostingAsync(c, rig.Company, Ct, "published", "Retention " + Guid.NewGuid().ToString("N")[..8]);
        }

        var (application, candidate, email) = await rig.ApplyAsync(posting: posting);
        await _h.ExecAsync("update hrm.candidates set phone = '+92 300 1111111', city = 'Lahore', national_id_kind = 'test_id', national_id_last4 = '6789', profile = '{\"skills\":[\"Excel\"],\"experience\":[\"Auditor\"]}'::jsonb where id = $1", Ct, candidate);
        await _h.ExecAsync("update hrm.applications set status = 'rejected', disposition_reason = 'Looked nervous', parsed = '{\"parser\":\"local\"}'::jsonb where id = $1", Ct, application);
        await _h.ExecAsync("insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, application_id, given_at, channel, created_at, created_by) values (gen_random_uuid(), $1, 'process_application', 'given', 'v1', $2, $3, 'careers_page', now(), $4)",
            Ct, candidate, application, _h.Clock.UtcNow.AddDays(-90), Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        await _h.ExecAsync("update hrm.job_postings set status = 'closed', closed_at = $2 where id = $1", Ct, posting.Posting, _h.Clock.UtcNow.AddDays(-daysAgo));
        await _h.RowAsync("hrm.application_answers", rig.Company, new Dictionary<string, object?> { ["application_id"] = application, ["candidate_id"] = candidate, ["question_id"] = posting.Question, ["value"] = new RowFactory.Json("\"I live near the office\"") }, Ct);
        await _h.RowAsync("hrm.interviews", rig.Company, new Dictionary<string, object?> { ["application_id"] = application, ["link"] = "https://meet.example.test/abc", ["location"] = "Room 4", ["change_reason"] = "Candidate asked" }, Ct);
        var card = await _h.RowAsync("hrm.scorecards", rig.Company, new Dictionary<string, object?> { ["application_id"] = application }, Ct);
        await _h.ExecAsync("update hrm.scorecards set status = 'submitted', submitted_at = now(), overall = 3, recommendation = 'yes', comment = 'Seemed nervous but clever' where id = $1", Ct, card["id"]);
        await _h.RowAsync("hrm.assessments", rig.Company, new Dictionary<string, object?> { ["application_id"] = application, ["summary"] = "Typed test result", ["score"] = 70m, ["max_score"] = 100m }, Ct);
        await _h.ExecAsync("""
            insert into hrm.application_stage_history (id, application_id, action, reason, at, created_at, created_by) select gen_random_uuid(), $1, 'rejected', 'Coughed during the interview', now(), now(), $2
            """, Ct, application, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var file = (Guid)(await _h.RowAsync("doc.files", rig.Company, new Dictionary<string, object?>
        {
            ["owner_type"] = "hrm.applications", ["owner_id"] = application, ["status"] = "clean", ["legal_hold"] = hold, ["storage_key"] = "t/" + Guid.NewGuid().ToString("N"),
        }, Ct))["id"]!;
        await _h.RowAsync("hrm.application_files", rig.Company, new Dictionary<string, object?> { ["application_id"] = application, ["file_id"] = file, ["kind"] = "resume" }, Ct);
        return new Closed(application, candidate, email, posting, file);
    }

    private string _log = string.Empty;

    private async Task RunAsync(string job)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync(job, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        var status = await jobs.StatusAsync(run, Ct);
        _log = status + ": " + string.Join(" | ", await jobs.LogsAsync(run, Ct));
        Assert.True(status == "succeeded", _log);
    }

    private async Task<string?> NameOfAsync(Guid candidate) => await _h.ScalarAsync<string?>("select first_name from hrm.candidates where id = $1", Ct, candidate);

    [Fact]
    public async Task BR_12_a_candidate_past_retention_without_pool_consent_is_anonymised_and_what_must_stay_stays()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var closed = await ClosedAsync(rig, daysAgo: 45);
        await _h.ExecAsync("insert into ntf.outbound_messages (id, channel, recipient, payload, attempts, status, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'email', $1, '{}'::jsonb, 1, 'sent', now(), $2, now(), $2)", Ct, closed.Email, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        await RunAsync("hrm.rec_retention");

        // Review S1.66c M1 (R-702): the address leaves the outbound queue, the message itself stays.
        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from ntf.outbound_messages where lower(recipient) = lower($1)", closed.Email));
        Assert.True(await OwnerScalarAsync<int>(_h, "select count(*)::int from ntf.outbound_messages where recipient like 'erased-%@erased.invalid' and status = 'sent'") >= 1);
        Assert.True("Erased" == await NameOfAsync(closed.Candidate), _log);
        Assert.StartsWith("erased-", await _h.ScalarAsync<string>("select email from hrm.candidates where id = $1", Ct, closed.Candidate), StringComparison.Ordinal);
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.candidates where id = $1 and (phone is not null or city is not null or national_id_last4 is not null or profile is not null or phone_hash is not null)", Ct, closed.Candidate));
        Assert.True(await _h.ScalarAsync<bool>("select anonymised_at is not null from hrm.candidates where id = $1", Ct, closed.Candidate));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.applications where id = $1 and (parsed is not null or disposition_reason is not null)", Ct, closed.Application));
        Assert.Equal("rejected", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, closed.Application));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.application_answers where application_id = $1 and value is not null", Ct, closed.Application));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.interviews where application_id = $1 and (link is not null or location is not null or change_reason is not null)", Ct, closed.Application));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.scorecards where application_id = $1 and comment is not null", Ct, closed.Application));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.scorecards where application_id = $1 and status = 'submitted' and overall = 3 and recommendation = 'yes'", Ct, closed.Application)); // the score stays
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.assessments where application_id = $1 and summary is not null", Ct, closed.Application));
        Assert.Equal("deleted", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, closed.File)); // the file is destroyed
        // What a recruiter wrote beside a stage goes, the stage itself stays (X3, R-3346; R-1186); outside an erasure the history takes no change.
        Assert.Equal((0, 1), (await _h.ScalarAsync<int>("select count(*)::int from hrm.application_stage_history where application_id = $1 and reason is not null", Ct, closed.Application),
            await _h.ScalarAsync<int>("select count(*)::int from hrm.application_stage_history where application_id = $1 and action = 'rejected'", Ct, closed.Application)));
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.application_stage_history set reason = 'again' where application_id = $1", Ct, closed.Application));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.candidate_consents where candidate_id = $1 and kind = 'process_application'", Ct, closed.Candidate)); // the consent record is the proof

        // The change log's values for the candidate read as erased: the subject's key is destroyed.
        Assert.Equal(1, await OwnerScalarAsync<int>(_h, "select count(*)::int from aud.subject_keys where person_id = $1 and destroyed_at is not null", closed.Candidate));
        // Review S1.66c H1: the erasure's own changes read no value of the cleared free text in the change log (it is classed, so only "changed" is kept).
        foreach (var seeded in new[] { "Looked nervous", "meet.example.test/abc", "Room 4", "Candidate asked", "Seemed nervous but clever", "Typed test result", "\"parser\"", "Coughed during the interview" })
        {
            Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from aud.change_log where changes::text like '%' || $1 || '%'", seeded));
        }

        // The address is free again: the same address can apply anew as somebody new.
        Assert.NotEqual(await CareersSupport.EmailHashAsync(fx, _h.Code, closed.Email, Ct), await _h.ScalarAsync<byte[]>("select email_hash from hrm.candidates where id = $1", Ct, closed.Candidate));
    }

    [Fact]
    public async Task BR_12_the_floor_of_thirty_days_applies_a_longer_setting_waits_and_pool_consent_keeps_the_candidate()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var young = await ClosedAsync(rig, daysAgo: 20); // inside the floor
        var pooled = await ClosedAsync(rig, daysAgo: 400);
        await _h.ExecAsync("insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by) values (gen_random_uuid(), $1, 'talent_pool', 'given', 'v1', $2, $3, 'careers_page', now(), $4)",
            Ct, pooled.Candidate, _h.Clock.UtcNow.AddDays(-30), _h.Clock.UtcNow.AddDays(300), Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var old = await ClosedAsync(rig, daysAgo: 100);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.rec.retention_days_after_close", "180", Ct); // the customer keeps them longer
        }

        await RunAsync("hrm.rec_retention");
        Assert.NotEqual("Erased", await NameOfAsync(young.Candidate));
        Assert.NotEqual("Erased", await NameOfAsync(old.Candidate)); // 100 days is inside the customer's 180
        Assert.NotEqual("Erased", await NameOfAsync(pooled.Candidate)); // consent in force

        // The pool consent runs out: the next run anonymises that candidate too, and the 180 days pass for the other.
        _h.Clock.Advance(TimeSpan.FromDays(320));
        // A run takes at most 200 candidates: when other tests left older ones in this customer, run again until this one is done (review S1.66d L8).
        for (var run = 0; run < 12 && "Erased" != await NameOfAsync(pooled.Candidate); run++)
        {
            await RunAsync("hrm.rec_retention");
        }

        Assert.True("Erased" == await NameOfAsync(pooled.Candidate), _log);
        Assert.Equal("Erased", await NameOfAsync(old.Candidate));
    }

    [Fact]
    public async Task BR_12_a_file_on_legal_hold_stops_the_erasure_and_nothing_of_that_candidate_changes()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var held = await ClosedAsync(rig, daysAgo: 60, hold: true);
        var free = await ClosedAsync(rig, daysAgo: 60);
        await RunAsync("hrm.rec_retention");
        Assert.NotEqual("Erased", await NameOfAsync(held.Candidate));
        Assert.Equal("clean", await _h.ScalarAsync<string>("select status from doc.files where id = $1", Ct, held.File));
        Assert.True("Erased" == await NameOfAsync(free.Candidate), _log);

        // Once the hold is lifted the next run erases them.
        await _h.ExecAsync("update doc.files set legal_hold = false where id = $1", Ct, held.File);
        await RunAsync("hrm.rec_retention");
        Assert.Equal("Erased", await NameOfAsync(held.Candidate));
    }

    [Fact]
    public async Task BR_12_a_privacy_officer_erases_on_request_and_an_open_offer_or_a_hire_stops_it()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var closed = await ClosedAsync(rig, daysAgo: 1);
        var refused = await _h.PostAsync(rig.Recruiter, $"{Staff}/candidates/{closed.Candidate}/erase", new { reason = "asked" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status); // the recruiter holds no erasure permission
        var erased = await _h.PostAsync(rig.Admin, $"{Staff}/candidates/{closed.Candidate}/erase", new { reason = "asked by the candidate" }, Ct);
        Assert.True(erased.Status == HttpStatusCode.OK, erased.Body);
        Assert.Equal("Erased", await NameOfAsync(closed.Candidate));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Admin, $"{Staff}/candidates/{closed.Candidate}/erase", new { reason = "again" }, Ct)).Status);

        // A candidate with an offer waiting for an answer is not erased (a pending hire), and neither is one who was hired.
        var c = await DraftedAsync(_h, fx);
        var (_, _) = await SentAsync(_h, fx, c);
        var open = await _h.PostAsync(rig.Admin, $"{Staff}/candidates/{c.Candidate}/erase", new { reason = "asked" }, Ct);
        Assert.Equal("errors.hrm.candidate.offer_open", open.Json.GetProperty("title").GetString());
        await _h.ExecAsync("update hrm.applications set status = 'hired' where id = $1", Ct, c.Application);
        var hired = await _h.PostAsync(rig.Admin, $"{Staff}/candidates/{c.Candidate}/erase", new { reason = "asked" }, Ct);
        Assert.Equal("errors.hrm.candidate.hired", hired.Json.GetProperty("title").GetString());
        Assert.NotEqual("Erased", await NameOfAsync(c.Candidate));
    }

    [Fact]
    public async Task BR_12_the_candidate_reads_their_own_data_and_erases_it_from_the_careers_page()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.EnableAsync(o, Ct);
        }

        var closed = await ClosedAsync(rig, daysAgo: 1);
        await MakeSignableAsync(_h, fx, closed.Candidate, closed.Email);
        var session = await SessionAsync(_h, fx, closed.Email);

        var data = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/me/data", session: session);
        Assert.True(data.Status == HttpStatusCode.OK, data.Body);
        Assert.Contains("Lahore", data.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("scorecard", data.Body.Replace("interview_scorecards", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store", data.Raw!.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/me/data")).Status);

        var noConfirm = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/erasure", new { confirm = "no" }, session: session);
        Assert.Equal(HttpStatusCode.BadRequest, noConfirm.Status);
        var erased = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/me/erasure", new { confirm = "erase" }, session: session);
        Assert.True(erased.Status == HttpStatusCode.OK, erased.Body);
        Assert.Equal("Erased", await NameOfAsync(closed.Candidate));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.candidate_accounts where candidate_id = $1", Ct, closed.Candidate)); // the sign-in is gone with the data
        Assert.Equal(HttpStatusCode.Unauthorized, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/me", session: session)).Status);
    }

    [Fact]
    public async Task BR_12_the_database_refuses_to_clear_a_submitted_scorecard_outside_an_erasure()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var closed = await ClosedAsync(rig, daysAgo: 1);
        await using var o = await OwnerAsync(_h);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "update hrm.scorecards set comment = null where application_id = $1", Ct, closed.Application));
        Assert.True(ex.ConstraintName == "ck_scorecards_rules", ex.Message);
        var offer = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, $"do $do$ begin perform set_config('erp.candidate_erasure', 'on', true); update hrm.scorecards set overall = 5 where application_id = '{closed.Application}'; end $do$", Ct));
        Assert.True(offer.ConstraintName == "ck_scorecards_rules", offer.Message); // even in an erasure only the comment may be cleared
    }

    [Fact]
    public async Task BR_12_candidates_who_cannot_be_erased_never_use_up_the_batch_of_those_who_can()
    {
        // Review S1.66c H2: more than a batch (200) of candidates with a talent-pool consent in force, then one due candidate: the due one is still anonymised.
        var rig = await PartBRig.CreateAsync(_h);
        var pooled = await ClosedAsync(rig, daysAgo: 400);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by) values (gen_random_uuid(), $1, 'talent_pool', 'given', 'v1', now(), now() + interval '300 days', 'careers_page', now(), $2)", Ct, pooled.Candidate, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
            await CareersSupport.ExecAsync(o, "alter table hrm.candidates disable trigger user; alter table hrm.applications disable trigger user", Ct);
            await CareersSupport.ExecAsync(o, """
                insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                select md5('pool' || g)::uuid, 'Pooled', 'Copy', 'p' || g || '@probe.test', decode(md5('ph' || g), 'hex') || decode(md5('qh' || g), 'hex'), 'careers_page', now(), now(), $1, now(), $1, 1 from generate_series(1, 210) g
                """, Ct, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
            await CareersSupport.ExecAsync(o, """
                insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, knockout, status, created_at, created_by, updated_at, updated_by, row_version)
                select md5('pa' || g)::uuid, a.company_id, md5('pool' || g)::uuid, a.posting_id, a.requisition_id, a.org_unit_id, 'careers_page', now(), false, '[]'::jsonb, 'rejected', now(), $2, now(), $2, 1
                from generate_series(1, 210) g, hrm.applications a where a.id = $1
                """, Ct, pooled.Application, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
            await CareersSupport.ExecAsync(o, """
                insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by)
                select gen_random_uuid(), md5('pool' || g)::uuid, 'talent_pool', 'given', 'v1', now(), now() + interval '300 days', 'careers_page', now(), $1 from generate_series(1, 210) g
                """, Ct, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
            await CareersSupport.ExecAsync(o, "alter table hrm.candidates enable trigger user; alter table hrm.applications enable trigger user", Ct);
        }

        var due = await ClosedAsync(rig, daysAgo: 45);
        await RunAsync("hrm.rec_retention");
        Assert.True("Erased" == await NameOfAsync(due.Candidate), _log);
        Assert.NotEqual("Erased", await NameOfAsync(pooled.Candidate)); // the pooled one stays
    }
}
