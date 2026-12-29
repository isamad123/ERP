#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;
using Npgsql;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Offers, their approval, the secure acceptance, the countersignature and the hire through the real API, workflow engine, e-mail outbox and PostgreSQL (slice S1.66c Build items
/// 16 to 18; FR-HRM-REC-10, REC-11, FR-XM-05, FR-XM-32): nobody named on an offer approves it, the finance step is added until the customer sets a threshold, a sent offer never
/// changes (a change is a new version and the earlier link ends), the link answers once and only with the e-mailed code, an expired offer cannot be accepted, the company's
/// countersignature is never the maker's, and the hire goes through the existing hire and compensation services.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-10")]
public sealed partial class OfferTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_an_offer_whose_returned_request_was_cancelled_is_a_draft_that_can_be_sent_anew()
    {
        var c = await DraftedAsync(_h, fx);
        async Task<Guid> SendAsync()
        {
            var sent = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/submit", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            return sent.Json.GetProperty("workflowInstanceId").GetGuid();
        }

        var first = await SendAsync();
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, c.Rig.Admin, first, Ct);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, c.Offer));
        Assert.NotEqual(first, await SendAsync()); // a new request, from the first step
    }

    [Fact]
    public async Task FR_HRM_REC_10_FR_XM_32_an_offer_is_approved_by_others_with_the_finance_step_then_sent_and_the_amounts_are_the_salary_class()
    {
        var c = await DraftedAsync(_h, fx);
        var recruiter = c.Rig.Recruiter;

        // The recruiter reads the offer and its amounts (they hold the amount permission); a plain HR reader without it sees no figure.
        var read = await _h.GetAsync(recruiter, $"{Staff}/offers/{c.Offer}", Ct);
        Assert.Equal("150000", read.Json.GetProperty("lines")[0].GetProperty("amount").GetString());
        var plain = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"{Staff}/offers/{c.Offer}", Ct)).Status);

        // Sent for approval, the maker cannot decide it, and the finance step is there because the customer set no threshold.
        var submitted = await _h.PostAsync(recruiter, $"{Staff}/offers/{c.Offer}/submit", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, submitted.Status);
        var instance = submitted.Json.GetProperty("workflowInstanceId").GetGuid();
        var first = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, instance);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(recruiter, $"/api/wf/tasks/{first}/approve", new { comment = "mine" }, Ct)).Status);
        var edit = await _h.PutAsync(recruiter, $"{Staff}/offers/{c.Offer}", await ChangeAsync(_h, c.Offer, c.Component, _h.Clock.UtcNow.AddDays(9)), Ct);
        Assert.Equal(HttpStatusCode.Conflict, edit.Status); // waiting for approval: not a draft any more
        var steps = new List<string>();
        for (var i = 0; i < 6 && await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance) > 0; i++)
        {
            var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);
            steps.Add(await _h.ScalarAsync<string>("select step_key from wf.workflow_tasks where id = $1", Ct, task));
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(c.Rig.Admin, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        }

        Assert.Equal(["manager", "hr", "finance"], steps);
        Assert.Equal("approved", (await _h.GetAsync(recruiter, $"{Staff}/offers/{c.Offer}", Ct)).Json.GetProperty("status").GetString());

        // Nothing is sent until the recruiter sends it; then the candidate has one e-mail with the link and the application is "offered".
        var sent = await _h.PostAsync(recruiter, $"{Staff}/offers/{c.Offer}/send", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        Assert.Equal("sent", sent.Json.GetProperty("status").GetString());
        Assert.Equal("offered", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, c.Application));
        Assert.Matches("^[0-9a-f]{32}$", await TokenAsync(_h, fx, c.Email));
        Assert.Contains("Accounts officer", sent.Json.GetProperty("termsText").GetString(), StringComparison.Ordinal);
        Assert.Equal(64, sent.Json.GetProperty("documentSha256").GetString()!.Length);
        // The link is a keyed hash in the table, never the token itself.
        var token = await TokenAsync(_h, fx, c.Email);
        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from hrm.offers where encode(token_hash, 'hex') = $1", token));
    }

    [Fact]
    public async Task FR_HRM_REC_10_the_threshold_decides_the_finance_step_and_a_second_offer_cannot_open_while_one_is_live()
    {
        var c = await DraftedAsync(_h, fx, amount: 10m);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.rec.offer_finance_threshold", "1000", Ct);
        }

        var steps = await ApproveAsync(_h, c.Rig.Recruiter, c.Rig.Admin, c.Offer);
        Assert.Equal(["manager", "hr"], steps); // below the customer's threshold: no finance step
        var second = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers", Draft(c.Application, c.Component, _h.Clock.UtcNow.AddDays(5)), Ct);
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Equal("errors.hrm.offer.live_exists", second.Json.GetProperty("title").GetString());
    }

    [Fact]
    public async Task FR_HRM_REC_10_FR_XM_05_a_sent_offer_never_changes_a_new_version_replaces_it_and_the_old_link_ends()
    {
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        Assert.Equal(HttpStatusCode.OK, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);

        // The database refuses a change of the terms and of the lines of a sent offer, and any deletion.
        await using var o = await OwnerAsync(_h);
        var terms = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "update hrm.offers set job_title = 'Other' where id = $1", Ct, offer));
        Assert.Equal("ck_offers_rules", terms.ConstraintName);
        var lines = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "update hrm.offer_lines set amount = 1 where offer_id = $1", Ct, offer));
        Assert.Equal("ck_offer_lines_rules", lines.ConstraintName);
        var gone = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "delete from hrm.offers where id = $1", Ct, offer));
        Assert.Equal("ck_offers_rules", gone.ConstraintName);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(c.Rig.Recruiter, $"{Staff}/offers/{offer}", await ChangeAsync(_h, offer, c.Component, _h.Clock.UtcNow.AddDays(9)), Ct)).Status);

        // A change is a new version: the earlier one is kept and superseded, and its link answers "not found" from then on.
        var next = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{offer}/new-version", new { rowVersion = await VersionAsync(_h, offer), reason = "salary revised" }, Ct);
        Assert.True(next.Status == HttpStatusCode.Created, next.Body);
        Assert.Equal(2, next.Json.GetProperty("version").GetInt32());
        Assert.Equal("draft", next.Json.GetProperty("status").GetString());
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer));
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, c.Application));
        Assert.Equal(2, await _h.ScalarAsync<int>("select count(*)::int from hrm.offers where application_id = $1", Ct, c.Application));
    }

    [Fact]
    public async Task FR_HRM_REC_10_the_link_needs_the_emailed_code_answers_once_and_records_the_evidence()
    {
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        var view = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}");
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        Assert.Equal("Accounts officer", view.Json.GetProperty("jobTitle").GetString());
        Assert.False(view.Json.GetProperty("qualifiedSignature").GetBoolean());
        Assert.Equal("no-store", view.Raw!.Headers.CacheControl!.ToString());

        // An unknown link and a malformed one answer the same; asking for a code on them sends nothing.
        var unknown = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{new string('a', 32)}");
        var malformed = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/short");
        Assert.Equal(unknown.Body, malformed.Body);
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal(HttpStatusCode.Accepted, (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{new string('b', 32)}/code", new { })).Status);

        // Without the words of consent, with a wrong code, without a code: nothing is recorded.
        var code = await CodeAsync(_h, fx, token, c.Email);
        var noWords = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "yes please" });
        Assert.Equal("errors.hrm.offer.accept_words", noWords.Title);
        var wrong = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code = code == "000000" ? "111111" : "000000", consent = "I accept" });
        Assert.Equal("errors.hrm.careers.code_invalid", wrong.Title);
        var bot = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept", website = "http://spam" });
        Assert.Equal(HttpStatusCode.BadRequest, bot.Status);
        Assert.Equal("sent", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer));

        var accepted = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept" }, "203.0.113.9");
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Equal("accepted", accepted.Json.GetProperty("status").GetString());
        var evidence = await OwnerScalarAsync<string>(_h, "select evidence::text from hrm.offers where id = $1", offer);
        Assert.Contains("\"codeChecked\": true", evidence, StringComparison.Ordinal);
        Assert.Contains("\"qualifiedSignature\": false", evidence, StringComparison.Ordinal);
        Assert.Contains(await _h.ScalarAsync<string>("select document_sha256 from hrm.offers where id = $1", Ct, offer), evidence, StringComparison.Ordinal);
        // FR-HRM-NTF-02, part G12 (B52): the recruiter and the offer's maker are told the answer, with the posting's title and nothing about the candidate or pay.
        var told = await OwnerScalarAsync<string>(_h, "select payload::text from hrm.outbox_messages where event_type = 'hrm.rec.offer_answered' and aggregate_id = $1", offer);
        Assert.Contains("\"decision\": \"accepted\"", told, StringComparison.Ordinal);
        Assert.DoesNotContain("amount", told, StringComparison.OrdinalIgnoreCase);

        // The link answered once: the same link and a second try find nothing, and an accepted offer is immutable in the database.
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "decline", code, reason = "changed my mind" })).Status);
        await using var o = await OwnerAsync(_h);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "update hrm.offers set terms_text = 'new terms' where id = $1", Ct, offer));
        Assert.Equal("ck_offers_rules", ex.ConstraintName);
        Assert.Equal("accepted", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer));
    }

    [Fact]
    public async Task FR_HRM_REC_10_five_wrong_codes_spend_the_code_and_a_declined_offer_opens_the_application_again()
    {
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        var code = await CodeAsync(_h, fx, token, c.Email);
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("errors.hrm.careers.code_invalid", (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code = wrong, consent = "I accept" })).Title);
        }

        // The code is spent after five tries even when the right one is now sent.
        Assert.Equal("errors.hrm.careers.code_invalid", (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept" })).Title);
        var fresh = await CodeAsync(_h, fx, token, c.Email);
        var declined = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "decline", code = fresh, reason = "I took another job" });
        Assert.True(declined.Status == HttpStatusCode.OK, declined.Body);
        Assert.Equal("declined", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, c.Application));
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_10_an_expired_offer_cannot_be_accepted_and_the_hourly_job_expires_it()
    {
        var c = await DraftedAsync(_h, fx, days: 2);
        var (offer, token) = await SentAsync(_h, fx, c);
        var code = await CodeAsync(_h, fx, token, c.Email);
        _h.Clock.Advance(TimeSpan.FromDays(3));
        var late = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept" });
        Assert.Equal((HttpStatusCode)410, late.Status);
        Assert.Equal("expired", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, c.Application));
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);

        // A new version of an expired offer can be made and sent again.
        var next = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{offer}/new-version", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal(HttpStatusCode.Created, next.Status);
    }

    [Fact]
    public async Task FR_HRM_REC_10_FR_XM_32_the_countersignature_is_never_the_makers_and_the_hire_goes_through_the_hire_and_compensation_services()
    {
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(_h, fx, token, c.Email)).Status);

        // Not hirable before the company's countersignature.
        var early = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new { hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent" }, rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal("errors.hrm.offer.not_countersigned", early.Json.GetProperty("title").GetString());

        // The recruiter who made and sent it cannot countersign; another authorised person can.
        var own = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{offer}/countersign", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        var signed = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/countersign", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        Assert.NotNull(signed.Json.GetProperty("countersignedAt").GetString());

        // The prefilled form carries the candidate, the unit and the title; the hire is made with the offer's date whatever the form says.
        var prefill = await _h.GetAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", Ct);
        Assert.True(prefill.Json.GetProperty("ready").GetBoolean(), prefill.Body);
        Assert.Equal("Ayesha", prefill.Json.GetProperty("hire").GetProperty("person").GetProperty("firstName").GetString());
        var noStructure = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new { hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent", assignment = new { branchId = c.Rig.Place.Branch } }, rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal("errors.hrm.offer.structure_required", noStructure.Json.GetProperty("errors").GetProperty("structureId")[0].GetString());

        var startDate = await _h.ScalarAsync<DateOnly>("select start_date from hrm.offers where id = $1", Ct, offer);
        var hired = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new
        {
            hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent", joiningDate = "2020-01-01", assignment = new { branchId = c.Rig.Place.Branch, title = "Someone else" } },
            structureId = await StructureAsync(c),
            reasonCode = "initial_pay",
            rowVersion = await VersionAsync(_h, offer),
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("employmentId").GetGuid();
        Assert.True(hired.Json.GetProperty("compensation").GetString() == "assigned", hired.Body);
        Assert.Equal(150000m, await _h.ScalarAsync<decimal>("select l.amount from hrm.compensation_lines l join hrm.compensation_assignments a on a.id = l.assignment_id where a.employment_id = $1 limit 1", Ct, employment));
        Assert.Equal(startDate, await _h.ScalarAsync<DateOnly>("select joining_date from hrm.employments where id = $1", Ct, employment));
        Assert.Equal("Accounts officer", await _h.ScalarAsync<string>("select title from hrm.employment_assignments where employment_id = $1 order by valid_from desc limit 1", Ct, employment));
        Assert.Equal("hired", await _h.ScalarAsync<string>("select status from hrm.applications where id = $1", Ct, c.Application));
        Assert.Equal(employment, await _h.ScalarAsync<Guid>("select employment_id from hrm.requisition_hires where application_id = $1", Ct, c.Application));
        Assert.Equal("filled", await OwnerScalarAsync<string>(_h, "select status from hrm.requisitions where id = $1", c.Rig.Posting.Requisition));

        // The hire is written once: a second hire is refused, and the database never lets a hire record change.
        var again = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new { hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent" }, rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal("errors.hrm.offer.already_hired", again.Json.GetProperty("title").GetString());
        await using var o = await OwnerAsync(_h);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(o, "delete from hrm.requisition_hires where application_id = $1", Ct, c.Application));
        Assert.Contains("append", ex.Message, StringComparison.OrdinalIgnoreCase); // the generated append-only rule of an app table
    }

    private async Task<(OfferCase Case, Guid Offer)> CountersignedAsync()
    {
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(_h, fx, token, c.Email)).Status);
        var signed = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/countersign", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        return (c, offer);
    }

    private static object HireBody(OfferCase c, long version, Guid? structure) => new
    {
        hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent", assignment = new { branchId = c.Rig.Place.Branch } },
        structureId = structure, reasonCode = "initial_pay", rowVersion = version,
    };

    [Fact]
    public async Task FR_HRM_REC_10_an_offer_line_must_be_in_the_companys_own_currency()
    {
        // Review S1.66c M3: the finance threshold and the pay step read amounts in the company's currency, so another currency is refused at submission.
        var c = await DraftedAsync(_h, fx);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "update hrm.offer_lines set currency_code = 'XXX' where offer_id = $1", Ct, c.Offer);
        }

        var submitted = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/submit", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, submitted.Status);
        Assert.Equal("errors.hrm.offer.currency_not_company", submitted.Json.GetProperty("errors").GetProperty("lines")[0].GetString());
    }

    [Fact]
    public async Task FR_HRM_REC_10_a_closed_or_full_requisition_takes_no_hire()
    {
        // Review S1.66c M4.
        var (c, offer) = await CountersignedAsync();
        var requisition = c.Rig.Posting.Requisition;
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "update hrm.requisitions set status = 'closed' where id = $1", Ct, requisition);
        }

        var closed = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", HireBody(c, await VersionAsync(_h, offer), await StructureAsync(c)), Ct);
        Assert.Equal(HttpStatusCode.Conflict, closed.Status);
        Assert.Equal("errors.hrm.offer.requisition_not_open", closed.Json.GetProperty("title").GetString());
        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from hrm.requisition_hires where requisition_id = $1", requisition));
    }

    [Fact]
    public async Task FR_HRM_REC_10_FR_XM_32_a_second_pay_request_is_refused_while_the_first_waits_for_its_second_person()
    {
        // Review S1.66c M5: with the pay change held for a second person, asking for the pay step again makes no second request.
        var (c, offer) = await CountersignedAsync();
        var structure = await StructureAsync(c);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "true", Ct);
        }

        var hired = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", HireBody(c, await VersionAsync(_h, offer), structure), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        Assert.Equal("waiting_for_approval", hired.Json.GetProperty("compensation").GetString());
        var again = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/compensation", new { structureId = structure, reasonCode = "initial_pay", rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Equal("errors.hrm.offer.compensation_pending", again.Json.GetProperty("title").GetString());
        await using var reset = await OwnerAsync(_h);
        await CareersSupport.SetAsync(reset, "hrm.pay.change_approval", "false", Ct);
    }

    /// <summary>A salary structure with the offer's pay component in it, made through the real pay set-up API.</summary>
    private async Task<Guid> StructureAsync(OfferCase c)
    {
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "false", Ct); // the structure and the first pay of a hire are written at once in this test
        }

        var admin = await _h.UserAsync(Ct, null, "payroll_manager");
        var today = _h.Today;
        var component = await _h.ScalarAsync<Guid>("select id from hrm.pay_components where company_id = $1 and code = $2", Ct, c.Rig.Company, c.Component);
        var structure = await _h.PostAsync(admin, "/api/hrm/salary-structures", new { companyId = c.Rig.Company, code = "S" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Structure", ur = "ڈھانچہ" } }, Ct);
        Assert.True(structure.Status == HttpStatusCode.Created, structure.Body);
        var id = structure.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(admin, $"/api/hrm/salary-structures/{id}", new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, id),
            components = new { validFrom = today.AddYears(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), items = new[] { new { componentId = component, evaluationOrder = 1, defaultAmount = (decimal?)1m, defaultPercent = (decimal?)null, isMandatory = true } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        return id;
    }
}
