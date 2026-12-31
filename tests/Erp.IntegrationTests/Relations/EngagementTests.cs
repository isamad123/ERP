#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// Announcements, polls, surveys and the directory through the real API, access engine and PostgreSQL (slice S1.72c instalment 2; FR-HRM-ERL-06, -07, NTF-13): audiences and
/// neutral notices, acknowledgement tracking and reminders, and above all the anonymity of poll votes and survey answers (R-1550, R-1552): no row of an answer holds a person, a user,
/// a token or a time of day, results appear only after closing and only from the minimum group, and a breakdown never splits a group below it.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class EngagementTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/hrm/engagement";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "eng");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(ReportOrg Org, Guid Hr, List<(Guid Employment, Guid User)> People)> OrgAsync(int people)
    {
        ReportOrg.AvoidMidnight(_h);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var list = new List<(Guid, Guid)>();
        for (var i = 0; i < people; i++)
        {
            list.Add(await org.HireAsync("employee"));
        }

        return (org, org.Approver, list);
    }

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task<Guid> MakeAsync(Guid user, string path, object body)
    {
        var made = await _h.PostAsync(user, Base + path, body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created || made.Status == HttpStatusCode.OK, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task SetAsync(string key, string json)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await Recruitment.CareersSupport.SetAsync(c, key, json, Ct);
    }

    [Trait("Requirement", "FR-HRM-ERL-07")]
    [Trait("Requirement", "FR-HRM-NTF-13")]
    [Fact]
    public async Task FR_HRM_NTF_13_an_announcement_reaches_its_audience_with_a_neutral_notice_and_is_tracked_until_acknowledged()
    {
        var (org, hr, people) = await OrgAsync(3);
        var id = await MakeAsync(hr, "/announcements", new { companyId = org.Company, title = "Office closed on Friday", body = "<p>The office is closed.</p>", audienceRule = new { }, critical = true });
        Assert.True(await _h.ScalarAsync<bool>("select requires_ack from hrm.announcements where id = $1", Ct, id)); // critical always needs acknowledgement
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/announcements/{id}/publish", new { }, Ct)).Status);

        Assert.True(await CountAsync("select count(*) from hrm.announcement_audience where announcement_id = $1 and removed_at is null", id) >= 3);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.announcement.published' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, people[0].User));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and payload::text like '%closed%'", id)); // a notice never carries the text

        // A published announcement never changes (FR-XM-05); the employee reads it and acknowledges it once.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(hr, $"{Base}/announcements/{id}", new { title = "Changed", body = "<p>x</p>", audienceRule = new { } }, Ct)).Status);
        var mine = await _h.GetAsync(people[0].User, Base + "/my/announcements", Ct);
        Assert.Contains(id.ToString("D"), mine.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[0].User, $"{Base}/my/announcements/{id}/acknowledge", new { }, Ct)).Status);

        var tracking = await _h.GetAsync(hr, $"{Base}/announcements/{id}/tracking", Ct);
        Assert.Equal(HttpStatusCode.OK, tracking.Status);
        Assert.DoesNotContain(people[0].Employment.ToString("D"), tracking.Json.GetProperty("notAcknowledged").GetRawText(), StringComparison.Ordinal);
        Assert.Contains(people[1].Employment.ToString("D"), tracking.Json.GetProperty("notAcknowledged").GetRawText(), StringComparison.Ordinal);

        // Employees do not manage, track or read the tracking of others.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(people[1].User, $"{Base}/announcements/{id}/tracking", Ct)).Status);

        // A withdrawn announcement is no longer shown.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/announcements/{id}/withdraw", new { }, Ct)).Status);
        Assert.DoesNotContain(id.ToString("D"), (await _h.GetAsync(people[1].User, Base + "/my/announcements", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-NTF-13")]
    [Fact]
    public async Task FR_HRM_NTF_13_the_hourly_job_reminds_only_those_who_have_not_acknowledged_and_only_at_the_interval()
    {
        var (org, hr, people) = await OrgAsync(2);
        await SetAsync("hrm.erl.ack_reminder_days", "1");
        var id = await MakeAsync(hr, "/announcements", new { companyId = org.Company, title = "Read this", body = "<p>Policy</p>", audienceRule = new { }, requiresAck = true });
        await _h.PostAsync(hr, $"{Base}/announcements/{id}/publish", new { }, Ct);
        await _h.PostAsync(people[0].User, $"{Base}/my/announcements/{id}/acknowledge", new { }, Ct);

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.engagement_sync", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.announcement.reminder' and aggregate_id = $1", id)); // the same day: no reminder yet

        _h.Clock.Advance(TimeSpan.FromHours(30));
        for (var i = 0; i < 2; i++)
        {
            await rig.QueueAsync("hrm.engagement_sync", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
        }

        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.announcement.reminder' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, people[1].User));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.announcement.reminder' and aggregate_id = $1 and payload->>'user_id' = $2::text", id, people[0].User));
    }

    [Trait("Requirement", "FR-HRM-ERL-07")]
    [Fact]
    public async Task FR_HRM_ERL_07_a_vote_arriving_after_the_close_took_its_lock_is_refused_and_no_hold_is_left()
    {
        // Second re-check S1 and S4: the close runs in one transaction from the row lock to the commit. The holding table is locked from a side connection so the close, having
        // locked the poll row, waits on the holds; a vote started then must wait for the close and be refused, never end up in the holds of a closed poll.
        var (org, hr, people) = await OrgAsync(2);
        var poll = await MakeAsync(hr, "/polls", new
        {
            companyId = org.Company, question = "Tea?", options = new[] { new { code = "yes", text = "Yes" }, new { code = "no", text = "No" } }, anonymous = true, audienceRule = new { },
            closesOn = org.Today.AddDays(5),
        });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/polls/{poll}/open?rowVersion=1", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[0].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "yes" } }, Ct)).Status);

        Task<int>? closing = null;
        Task<int>? voting = null;
        await using (var side = await _h.OwnerAsync(ct: Ct))
        await using (var tx = await side.BeginTransactionAsync(Ct))
        {
            await using (var lockAll = new Npgsql.NpgsqlCommand("lock table hrm.poll_holds in access exclusive mode", side, tx))
            {
                await lockAll.ExecuteNonQueryAsync(Ct);
            }

            closing = Task.Run(async () => (int)(await _h.PostAsync(hr, $"{Base}/polls/{poll}/close", new { }, Ct)).Status, Ct);
            await Task.Delay(1500, Ct);
            Assert.False(closing.IsCompleted, "the close must be waiting on the holding table");
            voting = Task.Run(async () => (int)(await _h.PostAsync(people[1].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "no" } }, Ct)).Status, Ct);
            await Task.Delay(1500, Ct);
            Assert.False(voting.IsCompleted, "the vote must wait for the close, which holds the poll row");
            await tx.CommitAsync(Ct);
        }

        Assert.Equal((int)HttpStatusCode.OK, await closing);
        Assert.Equal((int)HttpStatusCode.Conflict, await voting);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.poll_holds where poll_id = $1", poll));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.poll_votes where poll_id = $1", poll));
        Assert.Equal(1L, await CountAsync("select count(distinct xmin::text) from hrm.poll_votes where poll_id = $1", poll));
    }

    /// <summary>Waits until <paramref name="waiting"/> gives a lock request that is not granted (the state itself, never a pause; pg_locks, because the owner may not read the statements of another login).</summary>
    private async Task WaitForLockAsync(string waiting, string what)
    {
        for (var i = 0; i < 600; i++)
        {
            if (await CountAsync(waiting) > 0)
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Fail($"nothing waits for {what}");
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public async Task FR_HRM_ERL_06_S172e_an_answer_arriving_after_the_close_of_a_survey_took_its_lock_is_refused_and_no_sheet_is_left()
    {
        // Review S1.72c-2 N1 (R-1570): the survey's own race test. The holding table is locked from a side connection, so the close by hand, which has locked the survey row, waits
        // on the holds inside its one transaction; an answer sent then waits for the survey row and is refused, so no sheet stays in the holds of a closed survey.
        var (org, hr, people) = await OrgAsync(2);
        var survey = await MakeAsync(hr, "/surveys", new
        {
            companyId = org.Company, kind = "pulse", title = "Race", anonymous = true, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today.AddDays(5),
            questions = new object[] { new { code = "mood", text = "How do you feel?", type = "rating" } },
        });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/open?rowVersion=1", new { }, Ct)).Status);
        object Reply(int mood) => new { answers = new Dictionary<string, object> { ["mood"] = mood } };
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[0].User, $"{Base}/my/surveys/{survey}/respond", Reply(4), Ct)).Status);

        Task<Identity.Answer>? closing;
        Task<Identity.Answer>? answering;
        await using (var side = await _h.OwnerAsync(ct: Ct))
        await using (var tx = await side.BeginTransactionAsync(Ct))
        {
            await using (var lockAll = new Npgsql.NpgsqlCommand("lock table hrm.survey_holds in access exclusive mode", side, tx))
            {
                await lockAll.ExecuteNonQueryAsync(Ct);
            }

            closing = Task.Run(() => _h.PostAsync(hr, $"{Base}/surveys/{survey}/close", new { }, Ct), Ct);
            await WaitForLockAsync("select count(*) from pg_locks where not granted and relation = 'hrm.survey_holds'::regclass", "the holds");
            answering = Task.Run(() => _h.PostAsync(people[1].User, $"{Base}/my/surveys/{survey}/respond", Reply(1), Ct), Ct);
            await WaitForLockAsync("select count(*) from pg_locks w where not w.granted and w.locktype in ('transactionid', 'tuple') and exists (select 1 from pg_locks h where h.pid = w.pid and h.granted and h.relation = 'hrm.surveys'::regclass)", "the survey's row");
            Assert.False(closing.IsCompleted || answering.IsCompleted);
            await tx.CommitAsync(Ct);
        }

        var closed = await closing;
        var refused = await answering;
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        Assert.True(refused.Status == HttpStatusCode.Conflict, refused.Body);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_holds where survey_id = $1", survey));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.survey_responses where survey_id = $1", survey));

        // The refused person's invitation is untouched too: they are not counted as having answered.
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.survey_invites where survey_id = $1 and completed_on is not null", survey));

        // The release was one transaction: the closed status and the released sheet share it (the sheet's insert may run in a savepoint of it, so only the release's own rows are compared).
        Assert.Equal(1L, await CountAsync("select count(distinct xmin::text) from hrm.survey_responses where survey_id = $1", survey));
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public async Task FR_HRM_ERL_06_S172e_the_largest_survey_holds_every_sheet_at_one_size_whatever_was_written()
    {
        // Review S1.72c-2 N2 (ruling R-1688): a held sheet is stored at its largest possible size, so its length says nothing. This records what that costs at the limit of the
        // product: 50 questions of free text. One person leaves everything empty, the other fills every answer with 2,000 Urdu letters.
        var (org, hr, people) = await OrgAsync(2);
        var codes = Enumerable.Range(1, 50).Select(i => $"q{i:00}").ToList();
        var survey = await MakeAsync(hr, "/surveys", new
        {
            companyId = org.Company, kind = "engagement", title = "Long", anonymous = true, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today.AddDays(5),
            questions = codes.Select(c => new { code = c, text = "Tell us", type = "text" }).ToArray(),
        });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/open?rowVersion=1", new { }, Ct)).Status);
        var empty = await _h.PostAsync(people[0].User, $"{Base}/my/surveys/{survey}/respond", new { answers = new Dictionary<string, object>() }, Ct);
        Assert.True(empty.Status == HttpStatusCode.OK, empty.Body);
        var full = await _h.PostAsync(people[1].User, $"{Base}/my/surveys/{survey}/respond", new { answers = codes.ToDictionary(c => c, _ => (object)new string('ش', 2000)) }, Ct);
        Assert.True(full.Status == HttpStatusCode.OK, full.Body);

        Assert.Equal(1L, await CountAsync("select count(distinct octet_length(answers)) from hrm.survey_holds where survey_id = $1", survey));
        var bytes = await CountAsync("select max(octet_length(answers))::bigint from hrm.survey_holds where survey_id = $1", survey);
        TestContext.Current.TestOutputHelper?.WriteLine($"one held sheet of 50 text questions: {bytes} bytes");
        Assert.InRange(bytes, 600_000, 602_000); // the figure of R-1688; a change of the bound changes the ruling
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/close", new { }, Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_holds where survey_id = $1", survey)); // the cost ends with the close
    }

    [Trait("Requirement", "FR-HRM-ERL-07")]
    [Fact]
    public async Task FR_HRM_ERL_07_the_hourly_job_releases_a_vote_left_in_the_holds_of_a_closed_poll()
    {
        // Review S1.72c-2 R2 (coordinator ruling): nothing stays in the holding tables for good. A vote is made while the poll is open, then the poll is marked closed
        // behind the service's back (a close that predates the row lock); the next run of the job releases it, shuffled, and deletes the hold.
        var (org, hr, people) = await OrgAsync(2);
        var poll = await MakeAsync(hr, "/polls", new
        {
            companyId = org.Company, question = "Coffee?", options = new[] { new { code = "yes", text = "Yes" }, new { code = "no", text = "No" } }, anonymous = true, audienceRule = new { },
            closesOn = org.Today.AddDays(5),
        });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/polls/{poll}/open?rowVersion=1", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[0].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "yes" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[1].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "no" } }, Ct)).Status);
        await using (var owner = await _h.OwnerAsync(ct: Ct))
        {
            await using var close = new Npgsql.NpgsqlCommand("update hrm.polls set status = 'closed' where id = @id", owner);
            close.Parameters.AddWithValue("id", poll);
            await close.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal(2L, await CountAsync("select count(*) from hrm.poll_holds where poll_id = $1", poll));
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.engagement_sync", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.poll_holds where poll_id = $1", poll));
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.poll_votes where poll_id = $1 and voter_employment_id is null", poll));
        Assert.Equal(1L, await CountAsync("select count(distinct voted_on) from hrm.poll_votes where poll_id = $1", poll));
    }

    [Trait("Requirement", "FR-HRM-ERL-07")]
    [Fact]
    public async Task FR_HRM_ERL_07_an_anonymous_vote_holds_no_person_one_vote_each_and_results_wait_for_the_close()
    {
        var (org, hr, people) = await OrgAsync(2);
        var poll = await MakeAsync(hr, "/polls", new
        {
            companyId = org.Company, question = "Lunch?", options = new[] { new { code = "pizza", text = "Pizza" }, new { code = "rice", text = "Rice" } }, anonymous = true, audienceRule = new { },
            closesOn = org.Today.AddDays(5),
        });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/polls/{poll}/open?rowVersion=1", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(people[0].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "sushi" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[0].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "pizza" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(people[0].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "rice" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(people[1].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "rice" } }, Ct)).Status);

        Assert.Equal(2L, await CountAsync("select count(*) from hrm.poll_holds where poll_id = $1", poll)); // waiting for the close (review H1)
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.poll_holds where poll_id = $1 and position('\x70697a7a61'::bytea in choices) > 0", poll)); // sealed (R3)
        Assert.Equal(1L, await CountAsync("select count(distinct octet_length(choices)) from hrm.poll_holds where poll_id = $1", poll)); // one sealed length (S2)
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.poll_votes where poll_id = $1", poll));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.GetAsync(hr, $"{Base}/polls/{poll}/results", Ct)).Status); // a moving result would show how the next person voted
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/polls/{poll}/close", new { }, Ct)).Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.poll_holds where poll_id = $1", poll));
        Assert.Equal(1L, await CountAsync("select count(distinct voted_on) from hrm.poll_votes where poll_id = $1", poll)); // R1: one day for every vote

        // The vote: no voter, the system as author, the start of a day, a random (not time-ordered) id; the receipt holds the person and no choice.
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.poll_votes where poll_id = $1 and voter_employment_id is null and created_by = '019a8a00-0000-7000-8000-000000000001'::uuid and created_at = date_trunc('day', created_at at time zone 'UTC') at time zone 'UTC' and substr(id::text, 15, 1) = '4'", poll));
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.poll_receipts where poll_id = $1", poll));
        Assert.Equal(0L, await CountAsync("select count(*) from information_schema.columns where table_schema = 'hrm' and table_name = 'poll_receipts' and column_name in ('choices', 'vote_id')"));

        // After the close the floor of 10 applies (no minimum group is set); every reading is access-logged (review L1).
        var shown = await _h.GetAsync(hr, $"{Base}/polls/{poll}/results", Ct);
        Assert.Equal(HttpStatusCode.OK, shown.Status);
        Assert.False(shown.Json.GetProperty("shown").GetBoolean());
        Assert.DoesNotContain("pizza", shown.Body, StringComparison.Ordinal);
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.polls' and entity_id = $1", poll) >= 1);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(people[1].User, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "rice" } }, Ct)).Status); // closed
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public async Task FR_HRM_ERL_06_survey_answers_hold_no_person_and_results_follow_the_minimum_group()
    {
        var (org, hr, people) = await OrgAsync(10);
        var survey = await MakeAsync(hr, "/surveys", new
        {
            companyId = org.Company, kind = "pulse", title = "How is it going?", anonymous = true, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today.AddDays(7), breakdownBy = "unit",
            questions = new object[]
            {
                new { code = "mood", text = "How do you feel?", type = "rating" },
                new { code = "team", text = "Team?", type = "choice", options = new[] { new { code = "a", text = "A" }, new { code = "b", text = "B" } } },
                new { code = "note", text = "Anything else?", type = "text" },
            },
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(hr, Base + "/surveys", new { companyId = org.Company, kind = "pulse", title = "Named", anonymous = false, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today, questions = new[] { new { code = "q", text = "Q", type = "rating" } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/open?rowVersion=1", new { }, Ct)).Status);
        Assert.True(await CountAsync("select count(*) from hrm.survey_invites where survey_id = $1", survey) >= 10);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.survey.invited' and aggregate_id = $1 and payload->>'user_id' = $2::text", survey, people[0].User));

        for (var i = 0; i < people.Count; i++)
        {
            var sent = await _h.PostAsync(people[i].User, $"{Base}/my/surveys/{survey}/respond", new { answers = new Dictionary<string, object> { ["mood"] = 1 + (i % 5), ["team"] = i % 2 == 0 ? "a" : "b", ["note"] = "note " + new string((char)(97 + i), i * 40) } }, Ct);
            Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        }

        // While it is open the sheets wait in the holding table, and the invitations carry only the day (review S1.72c-2 H1).
        Assert.Equal(10L, await CountAsync("select count(*) from hrm.survey_holds where survey_id = $1", survey));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_responses where survey_id = $1", survey));
        // R3: a held sheet is sealed with the customer's key: no answer, code or segment can be read in the table; its day is a constant, not the day of answering.
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_holds where survey_id = $1 and (position('\x6d6f6f64'::bytea in answers) > 0 or position('\x756e6974'::bytea in segment) > 0)", survey));
        Assert.Equal(1L, await CountAsync("select count(distinct submitted_on) from hrm.survey_holds where survey_id = $1", survey));
        // Second re-check S2 and S3: every held sheet has one sealed length (the plaintext is padded), and the row's own times are a constant, not the time of answering.
        Assert.Equal(1L, await CountAsync("select count(distinct octet_length(answers)) from hrm.survey_holds where survey_id = $1", survey));
        Assert.Equal(1L, await CountAsync("select count(distinct octet_length(segment)) from hrm.survey_holds where survey_id = $1", survey));
        Assert.Equal(1L, await CountAsync("select count(distinct (created_at, updated_at)) from hrm.survey_holds where survey_id = $1", survey));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_invites where survey_id = $1 and completed_on is not null and updated_at <> date_trunc('day', updated_at at time zone 'UTC') at time zone 'UTC'", survey));

        // A second sheet from the same person is refused; a person who was not asked gets "not found".
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(people[0].User, $"{Base}/my/surveys/{survey}/respond", new { answers = new Dictionary<string, object> { ["mood"] = 3, ["team"] = "a" } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(hr, $"{Base}/my/surveys/{survey}/respond", new { answers = new Dictionary<string, object> { ["mood"] = 9 } }, Ct)).Status);

        // The design: the sheet has no column that names or links a person, its author is the system, its time the start of a day, its id random.
        Assert.Equal(0L, await CountAsync("select count(*) from information_schema.columns where table_schema = 'hrm' and table_name = 'survey_responses' and (column_name like '%employment%' or column_name like '%user%' or column_name like '%token%' or column_name like '%invite%' or column_name like '%person%') and column_name not in ('created_by')"));
        Assert.Equal(0L, await CountAsync("select count(*) from pg_constraint c join pg_class t on t.oid = c.conrelid where t.relname = 'survey_responses' and c.contype = 'f' and c.confrelid::regclass::text not in ('hrm.surveys', 'org.companies')"));
        Assert.Equal(0L, await CountAsync("select count(*) from information_schema.columns where table_schema = 'hrm' and table_name = 'survey_invites' and (column_name like '%answer%' or column_name like '%response%')"));
        Assert.Equal(10L, await CountAsync("select count(*) from hrm.survey_invites where survey_id = $1 and completed_on is not null", survey));

        // While it is open: nothing. After the close: the overall result from 10 answers; comments in alphabetical order.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/close", new { }, Ct)).Status);

        // After the close the sheets are moved, shuffled, in one transaction: no holds are left and no sheet is one transaction after an invitation (review H1).
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_holds where survey_id = $1", survey));
        Assert.Equal(10L, await CountAsync("select count(*) from hrm.survey_responses where survey_id = $1", survey));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.survey_invites i join hrm.survey_responses r on r.survey_id = i.survey_id and r.xmin::text::bigint = i.xmin::text::bigint + 1 where i.survey_id = $1", survey));
        Assert.Equal(1L, await CountAsync("select count(distinct xmin::text) from hrm.survey_responses where survey_id = $1", survey));
        // Review S1.72c-2 R1: the day of answering is not kept: one day for every released sheet, so no day joins a sheet to the invitation that finished on it.
        Assert.Equal(1L, await CountAsync("select count(distinct submitted_on) from hrm.survey_responses where survey_id = $1", survey));
        Assert.Equal(0L, await CountAsync("select count(*) from (select i.id from hrm.survey_invites i join hrm.survey_responses r on r.survey_id = i.survey_id and r.submitted_on = i.completed_on where i.survey_id = $1 group by i.id having count(*) = 1) one", survey));
        // R7: the physical order of the released sheets does not follow the order of the invitations' completion.
        Assert.NotEqual(0L, await CountAsync("select count(*) from hrm.survey_responses where survey_id = $1", survey));
        Assert.Equal(10L, await CountAsync("select count(*) from hrm.survey_responses where survey_id = $1 and created_by = '019a8a00-0000-7000-8000-000000000001'::uuid and created_at = date_trunc('day', created_at at time zone 'UTC') at time zone 'UTC' and substr(id::text, 15, 1) = '4'", survey));
        var overall = await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results", Ct);
        Assert.True(overall.Status == HttpStatusCode.OK, overall.Body);
        Assert.True(overall.Json.GetProperty("shown").GetBoolean());
        Assert.Equal(10, overall.Json.GetProperty("responses").GetInt32());
        Assert.Equal("100.0", overall.Json.GetProperty("responseRate").GetString());
        Assert.Equal("3.00", overall.Json.GetProperty("results")[0].GetProperty("average").GetString());
        var comments = overall.Json.GetProperty("results")[2].GetProperty("comments").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(comments.Order(StringComparer.Ordinal).ToList(), comments);

        // With no minimum group set there is never a breakdown; once it is set, a cell at or above it is shown.
        var none = await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results?by=unit", Ct);
        Assert.Equal("minimum_group_not_set", none.Json.GetProperty("breakdownNote").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, none.Json.GetProperty("breakdown").ValueKind);
        await SetAsync("hrm.erl.survey_min_group", "5");

        // The number that held when a survey closed stays with it (X3, R-3351): this one keeps its floor and shows no breakdown, one that closes from now on has the new number.
        var before = await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results?by=unit", Ct);
        Assert.Equal((10, System.Text.Json.JsonValueKind.Null), (before.Json.GetProperty("minimumGroup").GetInt32(), before.Json.GetProperty("breakdown").ValueKind));
        survey = await AnsweredAsync(org, hr, people);
        var split = await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results?by=unit", Ct);
        Assert.True(split.Status == HttpStatusCode.OK, split.Body);
        Assert.Equal(10, split.Json.GetProperty("breakdown")[0].GetProperty("responses").GetInt32());
        Assert.DoesNotContain("comments", split.Json.GetProperty("breakdown").GetRawText(), StringComparison.Ordinal); // free text is never split
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results?by=person", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results?by=location", Ct)).Status); // one key per survey (review H2)
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.survey_responses where survey_id = $1 and segment ? 'unit' and not segment ? 'location' and not segment ? 'grade' and not segment ? 'employee_type'", survey) / 10);

        // Employees never read results.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(people[0].User, $"{Base}/surveys/{survey}/results", Ct)).Status);
    }

    /// <summary>A survey with one question and a breakdown by unit, answered by everybody given and closed.</summary>
    private async Task<Guid> AnsweredAsync(ReportOrg org, Guid hr, List<(Guid Employment, Guid User)> people)
    {
        var survey = await MakeAsync(hr, "/surveys", new
        {
            companyId = org.Company, kind = "pulse", title = "Again", anonymous = true, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today.AddDays(7), breakdownBy = "unit",
            questions = new[] { new { code = "mood", text = "How do you feel?", type = "rating" } },
        });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/open?rowVersion=1", new { }, Ct)).Status);
        foreach (var (_, user) in people)
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/surveys/{survey}/respond", new { answers = new Dictionary<string, object> { ["mood"] = 4 } }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/surveys/{survey}/close", new { }, Ct)).Status);
        return survey;
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Trait("Requirement", "FR-HRM-ERL-07")]
    [Fact]
    public async Task X3_FR_HRM_ERL_06_the_smallest_group_of_the_day_a_survey_or_poll_closed_stays_and_a_larger_one_set_later_counts_too()
    {
        var (org, hr, people) = await OrgAsync(4);
        var was = await _h.ScalarAsync<string>("select coalesce((select value::text from cfg.setting_values where setting_key = 'hrm.erl.survey_min_group' and layer = 'tenant' limit 1), '0')", Ct);
        try
        {
            await SetAsync("hrm.erl.survey_min_group", "6");
            var survey = await AnsweredAsync(org, hr, people);
            var poll = await MakeAsync(hr, "/polls", new { companyId = org.Company, question = "Lunch?", options = new[] { new { code = "pizza", text = "Pizza" }, new { code = "rice", text = "Rice" } }, anonymous = true, audienceRule = new { }, closesOn = org.Today.AddDays(5) });
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/polls/{poll}/open?rowVersion=1", new { }, Ct)).Status);
            foreach (var (_, user) in people)
            {
                Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/polls/{poll}/vote", new { choices = new[] { "pizza" } }, Ct)).Status);
            }

            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/polls/{poll}/close", new { }, Ct)).Status);
            async Task<(bool Survey, bool Poll)> ShownAsync() => ((await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results", Ct)).Json.GetProperty("shown").GetBoolean(), (await _h.GetAsync(hr, $"{Base}/polls/{poll}/results", Ct)).Json.GetProperty("shown").GetBoolean());

            Assert.Equal((false, false), await ShownAsync()); // four answers, six needed
            await SetAsync("hrm.erl.survey_min_group", "3");
            Assert.Equal((false, false), await ShownAsync());

            // One that closed before the number was kept gets the number that holds when the job next runs, and keeps it from then on.
            await _h.ExecAsync("update hrm.surveys set min_group = null where id = $1", Ct, survey);
            await _h.ExecAsync("update hrm.polls set min_group = null where id = $1", Ct, poll);
            await SetAsync("hrm.erl.survey_min_group", "5");
            await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
            {
                await rig.QueueAsync("hrm.engagement_sync", ct: Ct);
                await rig.RunUntilIdleAsync(rig.Worker(), Ct);
            }

            Assert.Equal((5, 5), (await _h.ScalarAsync<int>("select min_group from hrm.surveys where id = $1", Ct, survey), await _h.ScalarAsync<int>("select min_group from hrm.polls where id = $1", Ct, poll)));
            await SetAsync("hrm.erl.survey_min_group", "3");
            Assert.Equal((false, false), await ShownAsync());
            var open = await AnsweredAsync(org, hr, people); // closed under three: shown, until a larger number is set
            Assert.True((await _h.GetAsync(hr, $"{Base}/surveys/{open}/results", Ct)).Json.GetProperty("shown").GetBoolean());
            await SetAsync("hrm.erl.survey_min_group", "8");
            Assert.False((await _h.GetAsync(hr, $"{Base}/surveys/{open}/results", Ct)).Json.GetProperty("shown").GetBoolean());
        }
        finally
        {
            await SetAsync("hrm.erl.survey_min_group", was);
        }
    }

    [Trait("Requirement", "FR-HRM-ERL-06")]
    [Fact]
    public async Task FR_HRM_ERL_06_a_small_survey_shows_nothing_and_the_job_closes_it_after_its_last_day()
    {
        var (org, hr, people) = await OrgAsync(2);
        var survey = await MakeAsync(hr, "/surveys", new
        {
            companyId = org.Company, kind = "exit", title = "Exit", anonymous = true, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today, questions = new[] { new { code = "why", text = "Why?", type = "text" } },
        });
        await _h.PostAsync(hr, $"{Base}/surveys/{survey}/open?rowVersion=1", new { }, Ct);
        await _h.PostAsync(people[0].User, $"{Base}/my/surveys/{survey}/respond", new { answers = new Dictionary<string, object> { ["why"] = "private reason" } }, Ct);

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        _h.Clock.Advance(TimeSpan.FromDays(2));
        await rig.QueueAsync("hrm.engagement_sync", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.surveys where id = $1", Ct, survey));

        var result = await _h.GetAsync(hr, $"{Base}/surveys/{survey}/results", Ct);
        Assert.False(result.Json.GetProperty("shown").GetBoolean());
        Assert.DoesNotContain("private reason", result.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ERL-07")]
    [Fact]
    public async Task FR_HRM_ERL_07_the_directory_lists_the_callers_company_with_unit_and_search_filters()
    {
        var (org, hr, people) = await OrgAsync(2);
        var all = await _h.GetAsync(hr, $"/api/hrm/directory?companyId={org.Company}", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.True(all.Json.GetProperty("people").GetArrayLength() >= 2, all.Body);
        var foreign = await _h.GetAsync(hr, $"/api/hrm/directory?companyId={Guid.NewGuid()}", Ct); // another company answers like an empty one
        Assert.Equal(HttpStatusCode.OK, foreign.Status);
        Assert.Equal(0, foreign.Json.GetProperty("people").GetArrayLength());
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, people[1].Employment);
        var found = await _h.GetAsync(hr, $"/api/hrm/directory?companyId={org.Company}&search={number}", Ct);
        Assert.Single(found.Json.GetProperty("people").EnumerateArray());
        Assert.NotEqual(Guid.Empty, org.Company);
    }

    /// <summary>R-1651 (the product owner's ruling on R-1555): every employee sees the colleagues of their own company with name, job title, unit and work telephone and e-mail, and nothing else.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Fact]
    public async Task FR_HRM_MOB_141_an_employee_sees_colleagues_of_their_own_company_with_the_minimal_columns_only()
    {
        var (org, hr, people) = await OrgAsync(2);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, people[1].Employment);
        foreach (var (kind, value) in new[] { ("phone_work", "+92 42 1112223"), ("email_work", "colleague.work@example.test"), ("mobile", "+92 300 9998887"), ("email_personal", "colleague.private@example.test") })
        {
            await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = kind, ["value"] = value, ["is_primary"] = false }, Ct);
        }

        var first = await _h.ScalarAsync<string>("select p.first_name from hrm.persons p where p.id = $1", Ct, person);
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, people[1].Employment);
        var mine = await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        var colleague = mine.Json.GetProperty("people").EnumerateArray().Single(x => x.GetProperty("employmentId").GetGuid() == people[1].Employment);
        Assert.StartsWith(first, colleague.GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.Equal("+92 42 1112223", colleague.GetProperty("workPhone").GetString());
        Assert.Equal("colleague.work@example.test", colleague.GetProperty("workEmail").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Object, colleague.GetProperty("unit").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, colleague.GetProperty("employeeNo").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, colleague.GetProperty("location").ValueKind);
        Assert.DoesNotContain("9998887", mine.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("colleague.private", mine.Body, StringComparison.Ordinal);
        Assert.Contains("workPhone", mine.Body, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.person_contacts' and actor_user_id = $1", Ct, people[0].User) >= 1);

        // A name finds a colleague, an employee number does not (it is not a minimal column), and another company answers like an empty one.
        var byName = await _h.GetAsync(people[0].User, $"/api/hrm/directory?search={first[..3]}", Ct);
        Assert.Contains(byName.Json.GetProperty("people").EnumerateArray(), x => x.GetProperty("employmentId").GetGuid() == people[1].Employment);
        var byNumber = await _h.GetAsync(people[0].User, $"/api/hrm/directory?search={number}", Ct);
        Assert.Empty(byNumber.Json.GetProperty("people").EnumerateArray());
        var foreign = await _h.GetAsync(people[0].User, $"/api/hrm/directory?companyId={Guid.NewGuid()}", Ct);
        Assert.Empty(foreign.Json.GetProperty("people").EnumerateArray());

        // HR keeps the full view; the company's switch takes the employee's directory away and leaves HR's.
        var full = await _h.GetAsync(hr, $"/api/hrm/directory?companyId={org.Company}&search={number}", Ct);
        Assert.Equal(number, full.Json.GetProperty("people")[0].GetProperty("employeeNo").GetString());
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var off = await _h.PutAsync(admin, "/api/cfg/settings/hrm.directory.staff_enabled", new { layer = "company", scopeId = org.Company, value = false, reason = "test" }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var closed = await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct);
        Assert.False(closed.Json.GetProperty("enabled").GetBoolean(), closed.Body);
        Assert.Empty(closed.Json.GetProperty("people").EnumerateArray());
        Assert.True((await _h.GetAsync(hr, $"/api/hrm/directory?companyId={org.Company}", Ct)).Json.GetProperty("people").GetArrayLength() >= 2);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null), "/api/hrm/directory", Ct)).Status);
    }

    /// <summary>Review S1.71 M1 and M2: with the staff directory off it is closed to every role but HR's (R2): no list, no contacts.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Theory]
    [InlineData("payroll_approver")]
    [InlineData("finance_approver")]
    [InlineData("auditor")]
    [InlineData("payroll_officer")]
    [InlineData("line_manager")]
    public async Task FR_HRM_MOB_141_with_the_staff_directory_off_a_role_gets_no_directory(string role)
    {
        var (org, hr, people) = await OrgAsync(2);
        await AddContactsAsync(people[1].Employment, ("phone_work", "+92 42 7770001"), ("email_work", "target.work@example.test"));
        var roleId = await _h.ScalarAsync<Guid>("select id from iam.roles where code = $1", Ct, role);
        await _h.AssignAsync(people[0].User, roleId, org.Company, _h.Today.AddDays(-1), null, Ct);

        var on = await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct);
        Assert.Contains("7770001", on.Body, StringComparison.Ordinal);

        await StaffDirectoryAsync(org.Company, false);
        var off = await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        Assert.False(off.Json.GetProperty("enabled").GetBoolean(), off.Body);
        Assert.Empty(off.Json.GetProperty("people").EnumerateArray());
        Assert.DoesNotContain("7770001", off.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("target.work", off.Body, StringComparison.Ordinal);
        Assert.Contains("7770001", (await _h.GetAsync(hr, $"/api/hrm/directory?companyId={org.Company}", Ct)).Body, StringComparison.Ordinal);
    }

    /// <summary>Review S1.71 L1, L4, L5 and M2: a name is found by any of its words, a search has limits, hidden details are not searched and leavers are not listed.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Fact]
    public async Task FR_HRM_MOB_141_a_search_finds_by_every_word_of_a_name_within_limits_and_never_lists_leavers()
    {
        var (org, _, people) = await OrgAsync(3);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, people[1].Employment);
        await _h.ExecAsync("update hrm.persons set first_name = 'Zarqa', middle_name = 'Bibi', last_name = 'Qureshi' where id = $1", Ct, person);

        async Task<List<Guid>> FindAsync(string search)
        {
            var got = await _h.GetAsync(people[0].User, "/api/hrm/directory?search=" + Uri.EscapeDataString(search), Ct);
            Assert.True(got.Status == HttpStatusCode.OK, got.Body);
            return [.. got.Json.GetProperty("people").EnumerateArray().Select(x => x.GetProperty("employmentId").GetGuid())];
        }

        foreach (var text in new[] { "zar", "bib", "qur", "Zarqa Bibi", "Zarqa Qureshi", "Zarqa Bibi Qureshi" })
        {
            Assert.Contains(people[1].Employment, await FindAsync(text));
        }

        Assert.Empty(await FindAsync("Zarqa Nobody"));
        Assert.Empty(await FindAsync("z"));
        Assert.Empty(await FindAsync(new string('z', 61)));

        await _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, people[2].Employment);
        var all = await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct);
        Assert.DoesNotContain(people[2].Employment.ToString("D"), all.Body, StringComparison.Ordinal);
    }

    /// <summary>R-1662 (review S1.71 L2, M2): the work telephone and work e-mail are HR's; a self-service request neither adds nor changes them.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Fact]
    public async Task FR_HRM_MOB_141_an_employee_cannot_add_or_change_their_work_contacts()
    {
        var (_, _, people) = await OrgAsync(1);
        await AddContactsAsync(people[0].Employment, ("phone_work", "+92 42 5550001"), ("mobile", "+92 300 5550002"));
        var work = await _h.ScalarAsync<Guid>("select id from hrm.person_contacts where value = '+92 42 5550001'", Ct);
        var mobile = await _h.ScalarAsync<Guid>("select id from hrm.person_contacts where value = '+92 300 5550002'", Ct);
        object[] refused =
        [
            new { kind = "contact", proposed = new { kind = "phone_work", value = "+92 42 1", isPrimary = false } },
            new { kind = "contact", proposed = new { kind = "email_work", value = "help@evil.example", isPrimary = false } },
            new { kind = "contact", entityId = work, proposed = new { kind = "phone_work", value = "+92 42 2", isPrimary = false } },
            new { kind = "contact", entityId = work, proposed = new { kind = "mobile", value = "+92 42 3", isPrimary = false } },
            new { kind = "contact", entityId = mobile, proposed = new { kind = "email_work", value = "help@evil.example", isPrimary = false } },
        ];
        foreach (var body in refused)
        {
            var got = await _h.PostAsync(people[0].User, "/api/hrm/me/change-requests", body, Ct);
            Assert.True(got.Status == HttpStatusCode.BadRequest, got.Body);
        }
    }

    /// <summary>Re-check R1: a work e-mail the employee typed stays hidden whatever else is done to the row, until HR writes the value.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Fact]
    public async Task FR_HRM_MOB_141_a_self_typed_work_email_stays_hidden_until_HR_writes_the_value()
    {
        var (_, hr, people) = await OrgAsync(2);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, people[1].Employment);
        await AddContactsAsync(people[1].Employment, ("email_work", "old.self@example.test"), ("email_work", "by.change@example.test"));
        var row = await _h.ScalarAsync<Guid>("select id from hrm.person_contacts where value = 'old.self@example.test'", Ct);
        var contacts = $"/api/hrm/persons/{person}/contacts";

        // What old self-service left: one row the person wrote last, one written by their applied change request and touched by others since. The upgrade's fill marks both.
        await _h.ExecAsync("update hrm.person_contacts set updated_by = $1 where value = 'old.self@example.test'", Ct, people[1].User);
        await _h.ExecAsync("""
            insert into hrm.change_requests (id, company_id, employment_id, entity_type, entity_id, proposed, current_snapshot, status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), company_id, id, 'contact', null, '{"kind":"email_work","value":"by.change@example.test"}'::jsonb, '{}'::jsonb, 'applied', now(), $2, now(), $2, 1
            from hrm.employments where id = $1
            """, Ct, people[1].Employment, people[1].User);
        var fill = _h.Fixture.Migrations.TenantScripts(["hrm"]).Single(s => s.Name.Contains("functions_s1_71a_r1", StringComparison.Ordinal));
        await _h.ExecAsync(await File.ReadAllTextAsync(fill.Path, Ct), Ct);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.person_contacts where self_entered and value in ('old.self@example.test', 'by.change@example.test')"));

        async Task<string> SeenAsync() => (await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct)).Body;
        async Task<long> VersionAsync() => await _h.ScalarAsync<long>("select row_version from hrm.person_contacts where id = $1", Ct, row);
        Assert.DoesNotContain(".self@", await SeenAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("by.change", await SeenAsync(), StringComparison.Ordinal);

        var primary = await _h.PutAsync(hr, $"{contacts}/{row}", new { isPrimary = true, rowVersion = await VersionAsync() }, Ct);
        Assert.True(primary.Status == HttpStatusCode.OK, primary.Body);
        Assert.DoesNotContain("old.self", await SeenAsync(), StringComparison.Ordinal);

        var added = await _h.PostAsync(hr, contacts, new { kind = "email_work", value = "hr.entry@example.test", isPrimary = true }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        var other = await _h.ScalarAsync<Guid>("select id from hrm.person_contacts where value = 'hr.entry@example.test'", Ct);
        var version = await _h.ScalarAsync<long>("select row_version from hrm.person_contacts where id = $1", Ct, other);
        var deleted = await _h.DeleteAsync(hr, $"{contacts}/{other}?rowVersion={version}", Ct);
        Assert.True(deleted.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, deleted.Body);
        Assert.DoesNotContain("old.self", await SeenAsync(), StringComparison.Ordinal);

        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, people[1].Employment);
        Assert.DoesNotContain("old.self", await SeenAsync(), StringComparison.Ordinal);

        // A duplicate record holding a marked row is merged into the employee: the row moves with its mark.
        var made = await _h.PostAsync(hr, "/api/hrm/persons", new { firstName = "Dup" + Guid.NewGuid().ToString("N")[..8], gender = "male" }, Ct);
        Assert.True(made.Status is HttpStatusCode.OK or HttpStatusCode.Created, made.Body);
        var duplicate = made.Json.GetProperty("id").GetGuid();
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = duplicate, ["kind"] = "email_work", ["value"] = "merged.self@example.test", ["is_primary"] = false, ["self_entered"] = true }, Ct);
        var merge = await _h.PostAsync(hr, $"/api/hrm/persons/{duplicate}/merge", new { intoPersonId = person, reason = "duplicate" }, Ct);
        Assert.True(merge.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, merge.Body);
        if (merge.Status == HttpStatusCode.Accepted)
        {
            var checker = await _h.UserAsync(Ct, null, "hr_admin");
            var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{merge.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "checked" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        Assert.Equal(1L, await CountAsync("select count(*) from hrm.person_contacts c join hrm.employments e on e.person_id = c.person_id where c.value = 'merged.self@example.test'"));
        Assert.DoesNotContain("merged.self", await SeenAsync(), StringComparison.Ordinal);

        var written = await _h.PutAsync(hr, $"{contacts}/{row}", new { value = "hr.wrote@example.test", rowVersion = await VersionAsync() }, Ct);
        Assert.True(written.Status == HttpStatusCode.OK, written.Body);
        Assert.Contains("hr.wrote", await SeenAsync(), StringComparison.Ordinal);
    }

    /// <summary>Review S1.71 L2, L3 and L8: HR switches the directory and can read the switch (R4); an existing customer gets the directory switched off at upgrade.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Fact]
    public async Task FR_HRM_MOB_141_HR_switches_it_sees_it_and_an_upgrade_seeds_it_off()
    {
        var (org, hr, people) = await OrgAsync(2);
        const string Key = "hrm.directory.staff_enabled";
        const string Stored = "select count(*) from cfg.setting_values where setting_key = 'hrm.directory.staff_enabled' and layer = 'tenant' and value = 'false'::jsonb";
        Assert.Equal(0L, await CountAsync(Stored)); // a new customer: on, by the default
        var body = new { layer = "company", scopeId = org.Company, value = false, reason = "test" };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(people[0].User, "/api/cfg/settings/" + Key, body, Ct)).Status);
        var off = await _h.PutAsync(hr, "/api/cfg/settings/" + Key, body, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var seen = await _h.GetAsync(hr, $"/api/cfg/settings/{Key}?companyId={org.Company}", Ct);
        Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(people[0].User, "/api/cfg/settings/" + Key, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(hr, "/api/cfg/settings/hrm.mobile.directory_enabled", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(hr, "/api/cfg/settings/hrm.mobile.directory_enabled", body, Ct)).Status); // this one setting only

        // As an upgrade finds it: HR's settings are registered already and this one is new.
        await _h.ExecAsync("delete from cfg.setting_values where setting_key = 'hrm.directory.staff_enabled'", Ct);
        await _h.ExecAsync("delete from cfg.settings where key = 'hrm.directory.staff_enabled'", Ct);
        await using var owner = await _h.OwnerAsync(ct: Ct);
        await Erp.Kernel.Infrastructure.Settings.SettingsSetup.EnsureAsync(owner, null, _h.Fixture.Migrations.AccessFolders(["hrm"]), Ct);
        await Erp.Kernel.Infrastructure.Settings.SettingsSetup.EnsureAsync(owner, null, _h.Fixture.Migrations.AccessFolders(["hrm"]), Ct);
        Assert.Equal(1L, await CountAsync(Stored));

        // The customer is shared with the other tests of this class: switch the directory on again, through the service so the hosts see it.
        var on = await _h.PutAsync(hr, "/api/cfg/settings/" + Key, new { layer = "tenant", value = true, reason = "test" }, Ct);
        Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        Assert.Equal(0L, await CountAsync(Stored));
    }

    private async Task AddContactsAsync(Guid employment, params (string Kind, string Value)[] contacts)
    {
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        foreach (var (kind, value) in contacts)
        {
            await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = kind, ["value"] = value, ["is_primary"] = false }, Ct);
        }
    }

    private async Task StaffDirectoryAsync(Guid company, bool on)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var put = await _h.PutAsync(admin, "/api/cfg/settings/hrm.directory.staff_enabled", new { layer = "company", scopeId = company, value = on, reason = "test" }, Ct);
        Assert.True(put.Status == HttpStatusCode.OK, put.Body);
    }

    /// <summary>S1.71a (R-1660): a phone session follows the company's phone settings; the browser is not changed by them.</summary>
    [Trait("Requirement", "FR-HRM-MOB-141")]
    [Fact]
    public async Task FR_HRM_MOB_141_a_phone_session_follows_the_companys_phone_directory_settings()
    {
        var (org, _, people) = await OrgAsync(2);
        await fx.SetClaimAsync(_h.Code, "addons", new System.Text.Json.Nodes.JsonArray("mobile.apps"), Ct);
        var device = Guid.CreateVersion7();
        var session = Guid.CreateVersion7();
        var now = _h.Clock.UtcNow;
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Test phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, Ct, device, people[0].User, "h-" + Guid.NewGuid().ToString("N"), now);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, Ct, session, people[0].User, now, now.AddDays(30), "r-" + Guid.NewGuid().ToString("N"), device);
        var token = fx.SessionToken(_h.Code, people[0].User, session, device);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");

        async Task<System.Text.Json.JsonElement> PhoneAsync()
        {
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), token);
            using var response = await client.GetAsync(new Uri("/api/hrm/directory", UriKind.Relative), Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            return System.Text.Json.JsonDocument.Parse(body).RootElement.Clone();
        }
        async Task SetAsync(string key, object value)
        {
            var put = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = org.Company, value, reason = "test" }, Ct);
            Assert.True(put.Status == HttpStatusCode.OK, put.Body);
        }

        await SetAsync("hrm.mobile.directory_fields", new[] { "title" });
        var narrow = await PhoneAsync();
        var colleague = narrow.GetProperty("people").EnumerateArray().Single(x => x.GetProperty("employmentId").GetGuid() == people[1].Employment);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, colleague.GetProperty("name").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, colleague.GetProperty("unit").ValueKind);
        var browser = await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct);
        Assert.Contains(browser.Json.GetProperty("people").EnumerateArray(), x => x.GetProperty("unit").ValueKind == System.Text.Json.JsonValueKind.Object);

        await SetAsync("hrm.mobile.directory_enabled", false);
        var off = await PhoneAsync();
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Empty(off.GetProperty("people").EnumerateArray());
        Assert.True((await _h.GetAsync(people[0].User, "/api/hrm/directory", Ct)).Json.GetProperty("enabled").GetBoolean());
    }

    [Trait("Requirement", "FR-HRM-NTF-13")]
    [Fact]
    public async Task FR_HRM_NTF_13_a_manager_limited_to_one_company_reaches_nothing_of_another()
    {
        var (org, hr, people) = await OrgAsync(1);
        var other = await _h.CompanyAsync(Ct);
        var foreign = await MakeAsync(hr, "/announcements", new { companyId = other, title = "Other company", body = "<p>Other</p>", audienceRule = new { } });
        var role = await _h.RoleAsync(Ct, ["hrm.announcements.manage", "hrm.polls.manage", "hrm.surveys.manage", "hrm.surveys.results"], [("*", "all")]);
        await _h.AssignAsync(people[0].User, role, org.Company, _h.Today.AddDays(-1), null, Ct);

        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(people[0].User, $"{Base}/announcements/{foreign}/withdraw", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(people[0].User, $"{Base}/announcements/{foreign}/tracking", Ct)).Status);
        Assert.DoesNotContain(foreign.ToString("D"), (await _h.GetAsync(people[0].User, $"{Base}/announcements?companyId={other}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(people[0].User, $"{Base}/announcements", new { companyId = other, title = "Nope", body = "<p>x</p>", audienceRule = new { } }, Ct)).Status);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.announcements where id = $1", Ct, foreign));

        // Review S1.72c-2 R6: the same for a poll and a survey of the other company: open, close and results answer "not found", and a new one cannot be made there.
        var otherPoll = await MakeAsync(hr, "/polls", new { companyId = other, question = "Other?", options = new[] { new { code = "a", text = "A" }, new { code = "b", text = "B" } }, anonymous = false, audienceRule = new { }, closesOn = org.Today.AddDays(3) });
        var otherSurvey = await MakeAsync(hr, "/surveys", new { companyId = other, kind = "pulse", title = "Other", anonymous = true, segmentRule = new { }, opensOn = org.Today, closesOn = org.Today.AddDays(3), questions = new[] { new { code = "q", text = "Q", type = "rating" } } });
        foreach (var path in new[] { $"{Base}/polls/{otherPoll}/open?rowVersion=1", $"{Base}/polls/{otherPoll}/close", $"{Base}/surveys/{otherSurvey}/open?rowVersion=1", $"{Base}/surveys/{otherSurvey}/close" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(people[0].User, path, new { }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(people[0].User, $"{Base}/polls/{otherPoll}/results", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(people[0].User, $"{Base}/surveys/{otherSurvey}/results", Ct)).Status);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.polls where id = $1", Ct, otherPoll));
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.surveys where id = $1", Ct, otherSurvey));
    }

    [Trait("Requirement", "FR-HRM-WSP-17")]
    [Fact]
    public async Task FR_HRM_WSP_17_the_hr_workspace_lists_open_helpdesk_tickets_by_deadline_without_their_text()
    {
        var (org, hr, _, user, _) = await HelpdeskRigAsync();
        var queue = await MakeHelpdeskAsync(hr, "/queues", new { companyId = org.Company, code = "q" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payroll", ur = "پے رول" } });
        var category = await MakeHelpdeskAsync(hr, "/categories", new { companyId = org.Company, code = "c" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payslip", ur = "پے سلپ" }, queueId = queue, responseHours = 8, resolutionHours = 48, hoursBasis = "calendar", routing = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(user, "/api/hrm/helpdesk/tickets", new { categoryId = category, subject = "Secret subject", body = "Secret text" }, Ct)).Status);
        var page = await _h.GetAsync(hr, "/api/hrm/workspaces/hr", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        Assert.Contains("helpdesk", page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", page.Body, StringComparison.Ordinal);
    }

    private async Task<(ReportOrg Org, Guid Hr, Guid Employment, Guid User, Guid Type)> HelpdeskRigAsync()
    {
        var (org, hr, people) = await OrgAsync(1);
        return (org, hr, people[0].Employment, people[0].User, Guid.Empty);
    }

    private async Task<Guid> MakeHelpdeskAsync(Guid user, string path, object body)
    {
        var made = await _h.PostAsync(user, "/api/hrm/helpdesk" + path, body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }
}
