#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Recruitment;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// The public anonymous-report API through the real host, case engine and PostgreSQL (slice S1.72b Build item 10, finding 5; FR-HRM-ERL-03, BR-14; threat model
/// <c>docs/security/employee-relations-threat-model.md</c>): closed until switched on, a report opens a case with no opener, no party and no address anywhere, the code is
/// the only way back, the team and the reporter exchange words through it, and the honeypot, the form token's age and both call limits hold.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-ERL-03")]
[Trait("Requirement", "BR-14")]
public sealed class AnonymousReportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string B = RelationsSupport.Base;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Host => TenancyFixture.HostOf(_h.Code);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "anr");
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task EnableAsync(bool enabled = true, int perAddress = 1_000, int perCustomer = 10_000)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await RelationsSupport.EnableAsync(c, Ct, enabled, perAddress, perCustomer);
    }

    private Task<CareersReply> Send(HttpMethod method, string path, object? json = null, string address = "198.51.100.61", string? token = null) =>
        CareersSupport.SendAsync(_h.App, Host, method, path, json, address: address, token: token,
            headers: [("User-Agent", "TestBrowser/1.0 (anonymous-report-probe)")], ct: Ct);

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    /// <summary>The page's form token, then a few seconds later (a person writes) the report; answers the code.</summary>
    private async Task<string> ReportAsync(Guid type, string summary, string address = "198.51.100.61")
    {
        var site = await Send(HttpMethod.Get, B, address: address);
        Assert.True(site.Status == HttpStatusCode.OK, site.Body);
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var sent = await Send(HttpMethod.Post, B + "/reports", new { typeId = type, summary, formToken = site.Json.GetProperty("formToken").GetString() }, address);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.Equal("received", sent.Json.GetProperty("status").GetString());
        return sent.Json.GetProperty("code").GetString()!;
    }

    private async Task<CareersReply> StatusAsync(string code, string address = "198.51.100.61") => await Send(HttpMethod.Post, B + "/reports/status", new { code }, address);

    /// <summary>
    /// What the public calls wrote for the case (the case, the members and stage move it opened with, the reporter's replies and its reporter row) holds no time of
    /// day: every time is the start of a UTC day, and so is the time inside each of their time-ordered ids (review R-1309, M4).
    /// </summary>
    private async Task AssertDayOnlyAsync(Guid id)
    {
        const string Midnight = "(({0}) at time zone 'UTC')::time = '00:00:00'::time";
        const string IdMs = "(('x' || lpad(substr(replace({0}::text, '-', ''), 1, 12), 16, '0'))::bit(64)::bigint % 86400000) = 0";
        string Day(string column) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Midnight, column);
        string IdDay(string column) => string.Format(System.Globalization.CultureInfo.InvariantCulture, IdMs, column);
        Assert.Equal(1L, await CountAsync($"select count(*) from hrm.cases where id = $1 and {Day("opened_at")} and {Day("created_at")} and {Day("stage_entered_at")} and {IdDay("id")}", id));
        Assert.Equal(0L, await CountAsync($"select count(*) from hrm.case_members where case_id = $1 and created_by = $2 and not ({Day("added_at")} and {Day("created_at")} and {IdDay("id")})", id,
            Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId));
        Assert.Equal(0L, await CountAsync($"select count(*) from hrm.case_stage_log where case_id = $1 and created_by = $2 and not ({Day("created_at")} and {IdDay("id")})", id,
            Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId));
        Assert.Equal(0L, await CountAsync($"select count(*) from hrm.case_notes where case_id = $1 and kind = 'reply' and author_user_id is null and not ({Day("captured_at")} and {Day("created_at")} and {IdDay("id")})", id));
        Assert.Equal(1L, await CountAsync($"select count(*) from hrm.case_anonymous_reporters where case_id = $1 and {Day("created_at")} and {Day("updated_at")} and {IdDay("id")}", id));
        // The change log is the one exception: the audit chain (S1.07) keeps every entry later than the one before, so an entry's time follows the customer's
        // other changes; its case entries are listed only to designated auditors (S1.72a M8), and coarsening it needs a change of the audit chain (R-1309).
        Assert.True(await CountAsync("select count(*) from aud.change_log where entity_id = $1 and ip_address is null", id) >= 1);
    }

    [Fact]
    public async Task FR_HRM_ERL_03_an_anonymous_report_opens_a_case_with_no_opener_party_or_address_and_its_code_is_the_only_way_back()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.DisciplinaryTypeAsync(kind: "complaint", intake: [r.Intake], anonymous: true);
        var closedType = await r.DisciplinaryTypeAsync(kind: "complaint", intake: [r.Intake]);

        // Closed until switched on: the same 404 as an unknown path.
        await EnableAsync(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, B)).Status);
        await EnableAsync();

        var site = await Send(HttpMethod.Get, B);
        Assert.True(site.Status == HttpStatusCode.OK, site.Body);
        Assert.Contains("TEST notice", site.Json.GetProperty("notice").GetString(), StringComparison.Ordinal);
        var listed = site.Json.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(type, listed);
        Assert.DoesNotContain(closedType, listed); // a type that does not allow anonymous reports is never offered
        Assert.Equal("no-store", site.Raw!.Headers.CacheControl!.ToString());
        Assert.Contains("noindex", string.Join(",", site.Raw.Headers.GetValues("X-Robots-Tag")), StringComparison.Ordinal);
        Assert.Equal("no-referrer", string.Join(",", site.Raw.Headers.GetValues("Referrer-Policy")));
        Assert.Equal(RelationsSupport.NoticeUr, (await Send(HttpMethod.Get, B + "?lang=ur")).Json.GetProperty("notice").GetString());

        // A form token younger than 3 seconds is refused; a type that does not allow anonymous reports too.
        var young = await Send(HttpMethod.Post, B + "/reports", new { typeId = type, summary = "Too quick", formToken = site.Json.GetProperty("formToken").GetString() });
        Assert.Equal(HttpStatusCode.BadRequest, young.Status);
        Assert.Equal("errors.hrm.relations.form_invalid", young.Title);
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var wrongType = await Send(HttpMethod.Post, B + "/reports", new { typeId = closedType, summary = "Wrong type", formToken = site.Json.GetProperty("formToken").GetString() });
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.Status);
        Assert.Equal("errors.hrm.relations.type_invalid", wrongType.Title);

        // A filled honeypot gets the normal answer and a code, and nothing is stored.
        var before = await CountAsync("select count(*) from hrm.case_anonymous_reporters");
        var trap = await Send(HttpMethod.Post, B + "/reports", new { typeId = type, summary = "Bot text", formToken = site.Json.GetProperty("formToken").GetString(), website = "http://spam.test" });
        Assert.Equal(HttpStatusCode.Accepted, trap.Status);
        Assert.Equal(before, await CountAsync("select count(*) from hrm.case_anonymous_reporters"));
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync(trap.Json.GetProperty("code").GetString()!)).Status);

        // The report: a case owned by the intake, source anonymous, no opener and no party; the code is kept only as a keyed hash.
        var code = await ReportAsync(type, "The cash count at the depot is signed without counting. TEST report.");
        Assert.Matches("^[0-9A-Z]{5}(-[0-9A-Z]{1,5}){5}$", code);
        var id = await _h.ScalarAsync<Guid>("select c.id from hrm.cases c join hrm.case_anonymous_reporters a on a.case_id = c.id where c.type_id = $1", Ct, type);

        // Review R-1309 (M4, the coordinator's ruling): the report keeps the start of its UTC day only, in every row and id it wrote and in its change-log entries,
        // and raises no notice when it arrives (the daily job tells the team).
        await AssertDayOnlyAsync(id);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1", id));
        Assert.Equal(1L, await CountAsync("""
            select count(*) from hrm.cases where id = $1 and source = 'anonymous' and opened_by is null and complainant_employment_id is null and respondent_employment_id is null
            and owner_user_id = $2
            """, id, r.Intake));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_anonymous_reporters where case_id = $1 and position(convert_to($2, 'UTF8') in code_hash) > 0", id, code.Replace("-", string.Empty, StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.Intake, id)).Status); // the intake owns it but reads it only once it declared no conflict
        var declared = await Send(HttpMethod.Post, $"{CaseRig.Cases}/{id}/declaration", new { noConflict = true }, address: "203.0.113.77", token: _h.Token(r.Intake));
        Assert.True(declared.Status == HttpStatusCode.OK, declared.Body); // a staff call: its address is recorded (the control of the check below)
        var read = await r.GetAsync(r.Intake, id);
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Equal("The cash count at the depot is signed without counting. TEST report.", read.Json.GetProperty("summary").GetString());

        // Status by the code (typed in lower case and without dashes too); a wrong code is the closed page's 404.
        var status = await StatusAsync(code.ToLowerInvariant().Replace("-", string.Empty, StringComparison.Ordinal));
        Assert.True(status.Status == HttpStatusCode.OK, status.Body);
        Assert.Equal("received", status.Json.GetProperty("status").GetString());
        Assert.True(status.Json.GetProperty("canReply").GetBoolean());
        Assert.Empty(status.Json.GetProperty("messages").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync("AAAAA-BBBBB-CCCCC-DDDDD-EEEEE-F")).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.case_anonymous_reporters where case_id = $1 and last_checked_on is not null", id));
        // Review M4: the reporter row keeps the day only: no time of the report or of a visit (updated_at is not moved by the status check).
        Assert.Equal(1L, await CountAsync("""
            select count(*) from hrm.case_anonymous_reporters where case_id = $1 and updated_at = created_at
            and (created_at at time zone 'UTC')::time = '00:00:00'::time
            """, id));

        // The team asks through the case (as the staff API, from an address that the change log does record), an internal note never reaches the reporter.
        Assert.Equal(HttpStatusCode.Created, (await r.NoteAsync(r.Intake, id, "Internal: check the depot's CCTV.")).Status);
        var asked = await Send(HttpMethod.Post, $"{CaseRig.Cases}/{id}/reporter-messages", new { text = "Which week did this happen?" }, address: "203.0.113.77", token: _h.Token(r.Intake));
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var withQuestion = (await StatusAsync(code)).Json;
        var messages = withQuestion.GetProperty("messages").EnumerateArray().ToList();
        var only = Assert.Single(messages);
        Assert.Equal("team", only.GetProperty("from").GetString());
        Assert.Equal("Which week did this happen?", only.GetProperty("text").GetString());
        Assert.DoesNotContain("CCTV", withQuestion.ToString(), StringComparison.Ordinal);
        Assert.False(only.TryGetProperty("author", out _));

        // The reporter answers with a fresh form token; the answer is a reply in the chain with no author, read by the team.
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var answered = await Send(HttpMethod.Post, B + "/reports/messages", new { code, text = "The last week of March. TEST.", formToken = withQuestion.GetProperty("formToken").GetString() });
        Assert.True(answered.Status == HttpStatusCode.Accepted, answered.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.case_notes where case_id = $1 and kind = 'reply' and author_user_id is null", id));
        var afterAnswer = (await StatusAsync(code)).Json.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("from").GetString()).ToList();
        Assert.Equal(["team", "you"], afterAnswer);
        Assert.True((await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/verify", Ct)).Json.GetProperty("intact").GetBoolean());

        await AssertDayOnlyAsync(id); // the reply too
        await using (var rig = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var noticesBefore = await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and event_type = 'hrm.case.attention'", id);
            await rig.QueueAsync("hrm.case_anonymous_notices", ct: Ct);
            await rig.RunUntilIdleAsync(rig.Worker(), Ct);
            Assert.True(await CountAsync("select count(*) from hrm.outbox_messages where aggregate_id = $1 and event_type = 'hrm.case.attention'", id) > noticesBefore);
            Assert.Equal(0L, await CountAsync("select count(*) from hrm.case_anonymous_reporters where case_id = $1 and notice_pending_on is not null", id));
        }

        // No address and no browser anywhere: not in the change log of the public calls, not in their details, not in any security event; the staff call keeps its address.
        Assert.Equal(0L, await CountAsync("select count(*) from aud.change_log where ip_address = '198.51.100.61'::inet or changes::text like '%198.51.100.61%' or changes::text like '%TestBrowser%'"));
        Assert.Equal(0L, await CountAsync("select count(*) from aud.security_events where details::text like '%198.51.100.61%' or details::text like '%TestBrowser%'"));
        Assert.True(await CountAsync("select count(*) from aud.change_log where entity_id = $1 and ip_address is null", id) >= 1);
        Assert.True(await CountAsync("select count(*) from aud.change_log where ip_address = '203.0.113.77'::inet and entity_type = 'hrm.case_members'") >= 1);

        // A withdrawn report takes no more messages (409), and its status says so.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/withdraw", new { reason = "Reported to the police instead. TEST." }, Ct)).Status);
        var closed = (await StatusAsync(code)).Json;
        Assert.Equal("closed", closed.GetProperty("status").GetString());
        Assert.False(closed.GetProperty("canReply").GetBoolean());
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var late = await Send(HttpMethod.Post, B + "/reports/messages", new { code, text = "One more thing.", formToken = closed.GetProperty("formToken").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Equal("errors.hrm.relations.report_closed", late.Title);
    }

    [Fact]
    public async Task FR_HRM_ERL_03_the_team_writes_to_the_reporter_only_on_an_anonymous_case_and_a_caller_with_a_token_is_still_anonymous()
    {
        var r = await CaseRig.CreateAsync(_h);
        await EnableAsync();
        var type = await r.DisciplinaryTypeAsync(kind: "complaint", intake: [r.Intake], anonymous: true);
        var named = await r.OpenAsync(await r.DisciplinaryTypeAsync());
        var refused = await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{named}/reporter-messages", new { text = "Hello" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.case.not_anonymous", refused.Body, StringComparison.Ordinal);

        // A signed-in employee who sends their token to the public page is not recorded as the opener: the case still has none.
        var site = await Send(HttpMethod.Get, B, token: _h.Token(r.ComplainantUser));
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var sent = await Send(HttpMethod.Post, B + "/reports", new { typeId = type, summary = "Sent while signed in. TEST.", formToken = site.Json.GetProperty("formToken").GetString() },
            token: _h.Token(r.ComplainantUser));
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var id = await _h.ScalarAsync<Guid>("select c.id from hrm.cases c join hrm.case_anonymous_reporters a on a.case_id = c.id where c.type_id = $1", Ct, type);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.cases where id = $1 and opened_by is null and created_by <> $2", id, r.ComplainantUser));
        Assert.Equal(0L, await CountAsync("select count(*) from aud.change_log where entity_id = $1 and actor_user_id = $2", id, r.ComplainantUser));
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.ComplainantUser, id)).Status);
    }

    [Fact]
    public async Task FR_HRM_ERL_03_the_call_limits_per_address_and_per_customer_answer_429_with_retry_after()
    {
        await EnableAsync(perAddress: 2);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "198.51.100.71")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "198.51.100.71")).Status);
        var third = await Send(HttpMethod.Get, B, address: "198.51.100.71");
        Assert.Equal(HttpStatusCode.TooManyRequests, third.Status);
        Assert.Equal("errors.hrm.relations.too_many", third.Title);
        Assert.NotNull(third.Raw!.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "198.51.100.72")).Status); // another address still enters
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "198.51.100.71")).Status); // the next minute starts again

        // The customer's limit counts every address together, in the database.
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await EnableAsync(perCustomer: 2);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "198.51.100.81")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "198.51.100.82")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(HttpMethod.Get, B, address: "198.51.100.83")).Status);
        Assert.Equal(1L, await CountAsync("select count(distinct key_hash) from hrm.public_rate_windows")); // the one fixed key of the customer, never one per address
    }

    [Fact]
    public async Task FR_HRM_ERL_03_an_invalid_body_is_refused_without_a_stack_and_the_code_never_travels_in_the_address()
    {
        await EnableAsync();
        var bad = await Send(HttpMethod.Post, B + "/reports", "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.DoesNotContain("Exception", bad.Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, B + "/reports/status?code=AAAAA-BBBBB")).Status); // no route takes a code in the address
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, B + "/reports/status", new { code = "x" })).Status);
    }
}
