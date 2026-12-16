#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The review follow-ups of part c that touch retention and erasure (slice S1.66d; review S1.66c L8, L9, L10 and M1): an erased candidate's open applications end with the erasure, a
/// candidate on a posting that never closes is due by the application's own end, a key that could not be destroyed at the time is destroyed by the next run, and the candidate's own copy
/// lists the messages sent to their address.
/// </summary>
public sealed partial class RetentionTests
{
    private static readonly Guid System = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;

    [Fact]
    public async Task BR_12_an_erasure_ends_the_open_applications_of_the_candidate_and_records_it()
    {
        // Review S1.66c L8 (R-1321).
        var rig = await PartBRig.CreateAsync(_h);
        var closed = await ClosedAsync(rig, daysAgo: 1);
        await _h.ExecAsync("update hrm.applications set status = 'active', disposition_reason = null where id = $1", Ct, closed.Application);
        var erased = await _h.PostAsync(rig.Admin, $"{Staff}/candidates/{closed.Candidate}/erase", new { reason = "asked by the candidate" }, Ct);
        Assert.True(erased.Status == HttpStatusCode.OK, erased.Body);
        Assert.Equal("withdrawn", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, closed.Application));
        Assert.True(await _h.ScalarAsync<bool>("select withdrawn_at is not null from hrm.applications where id = $1", Ct, closed.Application));
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.application_stage_history where application_id = $1 and kind = 'withdraw' and reason_code = 'erasure'", Ct, closed.Application));
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.application_stage_history where application_id = $1 and reason is not null", Ct, closed.Application)); // no text of a person is written
    }

    /// <summary>A rejected application on a posting that is still published: no closing date, or one in the future when <paramref name="closesLater"/>.</summary>
    private async Task<(Guid Application, Guid Candidate)> OpenPostingAsync(PartBRig rig, int endedDaysAgo, bool closesLater = false)
    {
        CareersPosting posting;
        await using (var c = await OwnerAsync(_h))
        {
            posting = await CareersSupport.PostingAsync(c, rig.Company, Ct, "published", "Open " + Guid.NewGuid().ToString("N")[..8], closesLater ? _h.Clock.UtcNow.AddDays(90) : null);
        }

        var (application, candidate, _) = await rig.ApplyAsync(posting: posting);
        await _h.ExecAsync("update hrm.applications set status = 'rejected' where id = $1", Ct, application);
        await using var o = await OwnerAsync(_h);
        await CareersSupport.ExecAsync(o, "insert into hrm.application_stage_history (id, application_id, kind, at, created_at, created_by) values (gen_random_uuid(), $1, 'reject', $2, $2, $3)", Ct, application, _h.Clock.UtcNow.AddDays(-endedDaysAgo), System);
        return (application, candidate);
    }

    [Fact]
    public async Task BR_12_a_rejected_candidate_on_a_posting_that_never_closes_is_due_by_the_applications_own_end()
    {
        // Review S1.66c L9 (R-1320).
        var rig = await PartBRig.CreateAsync(_h);
        var old = await OpenPostingAsync(rig, endedDaysAgo: 45);
        var young = await OpenPostingAsync(rig, endedDaysAgo: 10); // inside the 30-day floor
        var closing = await OpenPostingAsync(rig, endedDaysAgo: 45, closesLater: true); // the posting will still close: it waits for its close
        await RunAsync("hrm.rec_retention");
        Assert.True("Erased" == await NameOfAsync(old.Candidate), _log);
        Assert.NotEqual("Erased", await NameOfAsync(young.Candidate));
        Assert.NotEqual("Erased", await NameOfAsync(closing.Candidate));

        // An application that is still active keeps its candidate whatever the age of an earlier one.
        var live = await OpenPostingAsync(rig, endedDaysAgo: 90);
        await _h.ExecAsync("update hrm.applications set status = 'active' where id = $1", Ct, live.Application);
        await RunAsync("hrm.rec_retention");
        Assert.NotEqual("Erased", await NameOfAsync(live.Candidate));
    }

    [Fact]
    public async Task BR_12_a_subject_key_that_was_not_destroyed_at_the_erasure_is_destroyed_by_the_next_run()
    {
        // Review S1.66c L10 (R-1322): the key is destroyed after the commit; if that failed, the daily run finds the anonymised candidate again.
        var rig = await PartBRig.CreateAsync(_h);
        var closed = await ClosedAsync(rig, daysAgo: 45);
        await RunAsync("hrm.rec_retention");
        Assert.Equal("Erased", await NameOfAsync(closed.Candidate));
        Assert.Equal(1, await OwnerScalarAsync<int>(_h, "select count(*)::int from aud.subject_keys where person_id = $1 and destroyed_at is not null", closed.Candidate));

        // The failure: the key is live again (as if the destroy call had been lost).
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "update aud.subject_keys set wrapped_key = '\\x0102'::bytea, destroyed_at = null where person_id = $1", Ct, closed.Candidate);
        }

        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from aud.subject_keys where person_id = $1 and destroyed_at is not null", closed.Candidate));
        await RunAsync("hrm.rec_retention");
        Assert.Equal(1, await OwnerScalarAsync<int>(_h, "select count(*)::int from aud.subject_keys where person_id = $1 and destroyed_at is not null", closed.Candidate));
        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from aud.subject_keys where person_id = $1 and destroyed_at is null", closed.Candidate));
    }

    [Fact]
    public async Task BR_12_the_candidates_own_copy_lists_the_messages_sent_to_their_address_and_never_their_content()
    {
        // Review S1.66c M1 (R-1323).
        var rig = await PartBRig.CreateAsync(_h);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.EnableAsync(o, Ct);
        }

        var closed = await ClosedAsync(rig, daysAgo: 1);
        await MakeSignableAsync(_h, fx, closed.Candidate, closed.Email);
        await _h.ExecAsync("insert into ntf.outbound_messages (id, channel, recipient, payload, attempts, status, event_code, secret, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'email', $1, '{\"posting_title\":\"Clerk\"}'::jsonb, 1, 'sent', 'hrm.candidate.application_received', decode('0102', 'hex'), now(), $2, now(), $2)", Ct, closed.Email, System);
        var session = await SessionAsync(_h, fx, closed.Email);
        var data = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/me/data", session: session);
        Assert.True(data.Status == HttpStatusCode.OK, data.Body);
        var messages = data.Json.GetProperty("messages").EnumerateArray().ToList();
        Assert.Contains(messages, m => m.GetProperty("eventCode").GetString() == "hrm.candidate.application_received" && m.GetProperty("status").GetString() == "sent");
        Assert.All(messages, m => Assert.False(m.TryGetProperty("secret", out _) || m.TryGetProperty("payload", out _) || m.TryGetProperty("recipient", out _)));
        Assert.DoesNotContain("Clerk", data.Body, StringComparison.Ordinal);

        // After the erasure the address is gone from the log, so nothing is listed for it any more.
        var erased = await _h.PostAsync(rig.Admin, $"{Staff}/candidates/{closed.Candidate}/erase", new { reason = "asked" }, Ct);
        Assert.True(erased.Status == HttpStatusCode.OK, erased.Body);
        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from ntf.outbound_messages where lower(recipient) = lower($1)", closed.Email));
    }

    [Fact]
    public async Task BR_12_the_database_refuses_an_erasure_that_changes_more_than_the_text_it_clears()
    {
        // Review S1.66c L5 (R-1313): the escape of the rules is exactly the clearing of free text, nothing else, also for an offer.
        var rig = await PartBRig.CreateAsync(_h);
        var closed = await ClosedAsync(rig, daysAgo: 1);
        await using var o = await OwnerAsync(_h);
        // A scorecard: setting the comment to something else, or changing the result with it, is refused even inside an erasure.
        var text = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(o, $"do $do$ begin perform set_config('erp.candidate_erasure', 'on', true); update hrm.scorecards set comment = 'rewritten' where application_id = '{closed.Application}'; end $do$", Ct));
        Assert.Equal("ck_scorecards_rules", text.ConstraintName);
        var both = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(o, $"do $do$ begin perform set_config('erp.candidate_erasure', 'on', true); update hrm.scorecards set comment = null, recommendation = 'no' where application_id = '{closed.Application}'; end $do$", Ct));
        Assert.Equal("ck_scorecards_rules", both.ConstraintName);
        // Clearing the comment alone is what an erasure does and is accepted.
        await AccessHarness.ExecAsync(o, $"do $do$ begin perform set_config('erp.candidate_erasure', 'on', true); update hrm.scorecards set comment = null where application_id = '{closed.Application}'; end $do$", Ct);

        // An offer: the approver, the sender or the language cannot be rewritten in an erasure, and the text may only become empty.
        var c = await DraftedAsync(_h, fx);
        await ApproveAsync(_h, c.Rig.Recruiter, c.Rig.Admin, c.Offer);
        var sent = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/send", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        await _h.ExecAsync("update hrm.offers set status = 'declined', decline_reason = 'private reason', token_hash = null, responded_at = now() where id = $1", Ct, c.Offer);
        foreach (var sql in new[]
        {
            "decline_reason = 'rewritten'",
            "decided_by = gen_random_uuid()",
            "language = 'ur'",
            "sent_by = gen_random_uuid()",
            "decline_reason = null, document_sha256 = 'f'",
        })
        {
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(o, $"do $do$ begin perform set_config('erp.candidate_erasure', 'on', true); update hrm.offers set {sql} where id = '{c.Offer}'; end $do$", Ct));
            Assert.Equal("ck_offers_rules", ex.ConstraintName);
        }

        await AccessHarness.ExecAsync(o, $"do $do$ begin perform set_config('erp.candidate_erasure', 'on', true); update hrm.offers set decline_reason = null, terms_text = null, evidence = null, document_file_id = null, end_reason = null where id = '{c.Offer}'; end $do$", Ct);
        Assert.Equal(0, await _h.ScalarAsync<int>("select count(*)::int from hrm.offers where id = $1 and (decline_reason is not null or terms_text is not null)", Ct, c.Offer));
    }
}
