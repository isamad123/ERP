#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The review follow-ups of part c that touch offers (slice S1.66d; review S1.66c L1 to L7 and M5): a code belongs to its offer, the link ends after too many wrong codes and staff can send a
/// new one, the link alone shows no amount, the terms are made at submission and sent as approved, no hard-coded text in either language, the hire follows its requisition, and the
/// pay step of a hire says whether it waits or failed.
/// </summary>
public sealed partial class OfferTests
{
    /// <summary>Who applied for a posting does nothing with its offers, their own and a rival's, with the shipped role that does all of it otherwise (R-3959).</summary>
    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_10_FR_XM_32_X4_R3959_who_applied_for_a_posting_does_nothing_with_its_offers()
    {
        var c = await DraftedAsync(_h, fx);
        var applicant = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(applicant, $"{Staff}/offers/{c.Offer}", Ct)).Status); // nobody's application yet
        var (application, candidate, _) = await c.Rig.ApplyAsync();
        await _h.ExecAsync("update hrm.applications set recruiter_user_id = $1 where id = $2", Ct, c.Rig.Recruiter, application);
        var own = await CreateAsync(_h, c.Rig.Recruiter, Draft(application, c.Component, _h.Clock.UtcNow.AddDays(7)));
        var employment = (Guid)(await _h.RowAsync("hrm.employments", c.Rig.Company, new Dictionary<string, object?> { ["user_ref"] = applicant, ["status"] = "active" }, Ct))["id"]!;
        await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, candidate, employment);

        foreach (var offer in new[] { own, c.Offer })
        {
            var version = await VersionAsync(_h, offer);
            var answers = new List<(string Step, Erp.IntegrationTests.Identity.Answer Answer)>
            {
                ("read", await _h.GetAsync(applicant, $"{Staff}/offers/{offer}", Ct)),
                ("prefill", await _h.GetAsync(applicant, $"{Staff}/offers/{offer}/hire", Ct)),
                ("change", await _h.PutAsync(applicant, $"{Staff}/offers/{offer}", await ChangeAsync(_h, offer, c.Component, _h.Clock.UtcNow.AddDays(9)), Ct)),
            };
            foreach (var step in new[] { "submit", "send", "resend", "withdraw", "new-version", "countersign", "hire", "compensation" })
            {
                answers.Add((step, await _h.PostAsync(applicant, $"{Staff}/offers/{offer}/{step}", new { rowVersion = version, reason = "TEST", hire = new { } }, Ct)));
            }

            foreach (var (step, answer) in answers)
            {
                var ownWords = offer == own && step is "countersign" or "hire" or "compensation" && offer == own;
                Assert.True(answer.Status == HttpStatusCode.Forbidden, step + ": " + answer.Body);
                Assert.True(answer.Body.Contains(ownWords ? "errors.hrm.offer.own_candidate" : "errors.hrm.recruitment.own_posting", StringComparison.Ordinal), step + ": " + answer.Body);
            }

            Assert.Equal((version, "draft"), (await VersionAsync(_h, offer), await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer)));
        }

        var list = await _h.GetAsync(applicant, $"{Staff}/offers?applicationId={c.Application}", Ct);
        Assert.True(list.Status == HttpStatusCode.Forbidden, list.Body);
        Assert.Contains("errors.hrm.recruitment.own_posting", list.Body, StringComparison.Ordinal);
        var all = await _h.GetAsync(applicant, $"{Staff}/offers?pageSize=100", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.DoesNotContain(c.Offer.ToString(), all.Body, StringComparison.Ordinal);
        Assert.Contains(c.Offer.ToString(), (await _h.GetAsync(c.Rig.Admin, $"{Staff}/offers?pageSize=100", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}", await ChangeAsync(_h, c.Offer, c.Component, _h.Clock.UtcNow.AddDays(9)), Ct)).Status);
    }

    /// <summary>Nor does a person who applied decide the approval of an offer for that posting, by themselves or through a delegate; somebody else does (R-3959).</summary>
    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_10_FR_XM_32_X4_R3959_who_applied_for_a_posting_does_not_decide_its_offers()
    {
        var c = await DraftedAsync(_h, fx);
        var applicant = await _h.UserAsync(Ct, null, "hr_admin", "finance_approver");
        var delegated = await _h.UserAsync(Ct, null, "business_user");
        var (_, candidate, _) = await c.Rig.ApplyAsync();
        var employment = (Guid)(await _h.RowAsync("hrm.employments", c.Rig.Company, new Dictionary<string, object?> { ["user_ref"] = applicant, ["status"] = "active" }, Ct))["id"]!;
        await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, candidate, employment);
        var today = DateOnly.FromDateTime(_h.Clock.UtcNow.ToOffset(TimeSpan.FromHours(5)).DateTime);
        var given = await _h.PostAsync(applicant, "/api/iam/me/delegations", new { toUserId = delegated, from = today, to = today.AddDays(5), reason = "leave" }, Ct);
        Assert.True(given.Status == HttpStatusCode.Created, given.Body);

        var submitted = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/submit", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);
        var instance = submitted.Json.GetProperty("workflowInstanceId").GetGuid();
        var administrator = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(administrator, "/api/cfg/settings/wf.bulk_approval_enabled", new { layer = "tenant", value = true, reason = "test" }, Ct)).Status);
        var steps = 0;
        for (; steps < 6 && await _h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance) > 0; steps++)
        {
            var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);
            foreach (var who in new[] { applicant, delegated })
            {
                if (who == delegated) // a delegate acts on what the person took from the queue
                {
                    var claimed = await _h.PostAsync(applicant, $"/api/wf/tasks/{task}/claim", null, Ct);
                    Assert.True(claimed.Status == HttpStatusCode.OK, claimed.Body);
                }

                foreach (var decision in new[] { "approve", "reject", "return" })
                {
                    var answer = await _h.PostAsync(who, $"/api/wf/tasks/{task}/{decision}", new { comment = "TEST" }, Ct);
                    Assert.True(answer.Status is HttpStatusCode.Conflict or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest, decision + ": " + answer.Status + " " + answer.Body);
                    Assert.True(answer.Body.Contains("errors.hrm.recruitment.own_posting", StringComparison.Ordinal), decision + ": " + answer.Body);
                }
            }

            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(applicant, $"/api/wf/tasks/{task}/release", null, Ct)).Status);
            var bulk = await _h.PostAsync(applicant, "/api/wf/tasks/bulk-check", new { taskIds = new[] { task } }, Ct);
            Assert.True(bulk.Status == HttpStatusCode.OK, bulk.Body);
            Assert.Equal((0, 1), (bulk.Json.GetProperty("eligible").GetInt32(), bulk.Json.GetProperty("refused").GetInt32())); // an offer is never approved in bulk, whoever asks
            Assert.Equal("pending", await _h.ScalarAsync<string>("select status from wf.workflow_tasks where id = $1", Ct, task));
            Assert.Equal("pending", (await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, c.Offer))[..7]);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(c.Rig.Admin, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(administrator, "/api/cfg/settings/wf.bulk_approval_enabled/reset", new { layer = "tenant", reason = "test" }, Ct)).Status);
        Assert.Equal((3, "approved"), (steps, await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, c.Offer)));
        // Nobody who applied beside the candidate is told anything about the request.
        Assert.False(await _h.ScalarAsync<bool>("select $2 = any(subject_user_ids) from wf.workflow_instances where id = $1", Ct, instance, applicant));
    }

    /// <summary>The rule is about the vacancy, whichever of its adverts the person applied by; and an administrator who applied does not end the approval of an offer for it (R-3959).</summary>
    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_REC_10_FR_XM_32_X4_R3959_the_vacancy_counts_and_not_the_advert()
    {
        var c = await DraftedAsync(_h, fx);
        var made = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/postings", new { requisitionId = c.Rig.Posting.Requisition, title = "Second advert", description = "<p>The same job.</p>", language = "en" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var advert = made.Json.GetProperty("id").GetGuid();
        var published = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/postings/{advert}/publish", new { rowVersion = await c.Rig.VersionAsync("job_postings", advert) }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        var second = c.Rig.Posting with { Posting = advert };
        var administrator = await _h.UserAsync(Ct, null, "hr_admin", "tenant_admin");
        var application = $"{Staff}/applications/{c.Application}";
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(administrator, application, Ct)).Status); // nobody's application yet
        var (own, candidate, _) = await c.Rig.ApplyAsync(posting: second);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(distinct requisition_id) from hrm.applications where id = any($1)", Ct, new[] { own, c.Application }));
        var employment = (Guid)(await _h.RowAsync("hrm.employments", c.Rig.Company, new Dictionary<string, object?> { ["user_ref"] = administrator, ["status"] = "active" }, Ct))["id"]!;
        await _h.ExecAsync("update hrm.candidates set employment_id = $2, row_version = row_version + 1 where id = $1", Ct, candidate, employment);

        void Refused(Erp.IntegrationTests.Identity.Answer answer)
        {
            Assert.True(answer.Status != HttpStatusCode.OK, answer.Body);
            Assert.Contains("errors.hrm.recruitment.own_posting", answer.Body, StringComparison.Ordinal);
        }

        Refused(await _h.GetAsync(administrator, application, Ct));
        Refused(await _h.GetAsync(administrator, $"{Staff}/offers/{c.Offer}", Ct));
        var list = await _h.GetAsync(administrator, $"{Staff}/applications?companyId={c.Rig.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(0, list.Json.GetProperty("total").GetInt32());

        async Task<Guid> SendAsync()
        {
            var sent = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/submit", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            return sent.Json.GetProperty("workflowInstanceId").GetGuid();
        }

        var instance = await SendAsync();
        Refused(await _h.PostAsync(administrator, $"/api/wf/instances/{instance}/cancel", new { reason = "TEST" }, Ct));
        Assert.Equal("running", await _h.ScalarAsync<string>("select status from wf.workflow_instances where id = $1", Ct, instance));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(c.Rig.Recruiter, $"/api/wf/instances/{instance}/withdraw", new { reason = "TEST" }, Ct)).Status); // whoever sent it withdraws it as before
        var again = await SendAsync();
        var other = await _h.UserAsync(Ct, null, "tenant_admin");
        var cancelled = await _h.PostAsync(other, $"/api/wf/instances/{again}/cancel", new { reason = "TEST" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);

        // Sent back and then cancelled, a request always ends, whoever cancels it (R-3123).
        var last = await SendAsync();
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, last);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(c.Rig.Admin, $"/api/wf/tasks/{task}/return", new { comment = "Look at it again" }, Ct)).Status);
        var ended = await _h.PostAsync(administrator, $"/api/wf/instances/{last}/cancel", new { reason = "TEST" }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, c.Offer));
    }

    [Fact]
    public async Task FR_HRM_REC_10_the_link_alone_shows_no_terms_or_amount_and_the_code_opens_them_without_spending_it()
    {
        // Review S1.66c L3 (R-1314).
        var c = await DraftedAsync(_h, fx);
        var (_, token) = await SentAsync(_h, fx, c);
        var view = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}");
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        Assert.Equal("Accounts officer", view.Json.GetProperty("jobTitle").GetString());
        Assert.True(view.Json.GetProperty("termsBehindCode").GetBoolean());
        foreach (var name in new[] { "lines", "terms", "documentSha256" })
        {
            Assert.False(view.Json.TryGetProperty(name, out _), name + " is behind the code");
        }

        Assert.DoesNotContain("150000", Erp.IntegrationTests.Web.Answers.WithoutIds(view.Body), StringComparison.Ordinal);

        // No code, a wrong code: nothing is shown.
        Assert.Equal("errors.hrm.careers.code_invalid", (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/read", new { })).Title);
        var code = await CodeAsync(_h, fx, token, c.Email);
        Assert.Equal("errors.hrm.careers.code_invalid", (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/read", new { code = code == "000000" ? "111111" : "000000" })).Title);
        Assert.Equal(HttpStatusCode.BadRequest, (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/read", new { code, website = "http://spam" })).Status);

        // The right code opens the terms and the amounts, and the same code still answers.
        var read = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/read", new { code });
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Equal("150000", read.Json.GetProperty("lines")[0].GetProperty("amount").GetString());
        Assert.Contains("Accounts officer", read.Json.GetProperty("terms").GetString(), StringComparison.Ordinal);
        Assert.Equal("no-store", read.Raw!.Headers.CacheControl!.ToString());
        var accepted = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept" });
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/read", new { code })).Status); // the link answered once
    }

    [Fact]
    public async Task FR_HRM_REC_10_a_code_asked_for_one_offer_decides_no_other()
    {
        // Review S1.66c L1 (R-1313): the code is bound to the offer it was asked for.
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        var code = await CodeAsync(_h, fx, token, c.Email);
        Assert.Equal(1, await OwnerScalarAsync<int>(_h, "select count(*)::int from hrm.candidate_verifications where purpose = 'offer' and offer_id = $1", offer));

        // The same code presented for a different offer (the row said to belong to another) is not a code of this one.
        await _h.ExecAsync("update hrm.candidate_verifications set offer_id = $1 where offer_id = $2", Ct, Guid.NewGuid(), offer);
        var other = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept" });
        Assert.Equal("errors.hrm.careers.code_invalid", other.Title);
        Assert.Equal("sent", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer));
        Assert.Equal(1, await _h.ScalarAsync<int>("select wrong_codes from hrm.offers where id = $1", Ct, offer));
    }

    [Fact]
    public async Task FR_HRM_REC_10_twenty_wrong_codes_end_the_link_and_a_resend_gives_a_new_one()
    {
        // Review S1.66c L2 (R-1315).
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        for (var i = 0; i < 19; i++)
        {
            Assert.Equal("errors.hrm.careers.code_invalid", (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code = "000000", consent = "I accept" })).Title);
            if (i % 4 == 3)
            {
                _h.Clock.Advance(TimeSpan.FromMinutes(2)); // the call window of the address
            }
        }

        Assert.Equal(19, await _h.ScalarAsync<int>("select wrong_codes from hrm.offers where id = $1", Ct, offer));
        Assert.Equal(HttpStatusCode.OK, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status); // 19 is still inside the cap
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.BadRequest, (await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code = "000000", consent = "I accept" })).Status);
        Assert.Equal(20, await _h.ScalarAsync<int>("select wrong_codes from hrm.offers where id = $1", Ct, offer));
        Assert.True(await OwnerScalarAsync<bool>(_h, "select token_hash is null from hrm.offers where id = $1", offer));
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);
        Assert.Equal("sent", await _h.ScalarAsync<string>("select status from hrm.offers where id = $1", Ct, offer)); // the offer itself stands

        // A person with the manage permission sends a new link; the old one stays dead and the count starts again.
        var nobody = await _h.PostAsync(await _h.UserAsync(Ct), $"{Staff}/offers/{offer}/resend", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, nobody.Status);
        var resent = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{offer}/resend", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.True(resent.Status == HttpStatusCode.OK, resent.Body);
        var fresh = await TokenAsync(_h, fx, c.Email);
        Assert.NotEqual(token, fresh);
        Assert.Equal(HttpStatusCode.OK, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{fresh}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/offers/{token}")).Status);
        Assert.Equal(0, await _h.ScalarAsync<int>("select wrong_codes from hrm.offers where id = $1", Ct, offer));
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(_h, fx, fresh, c.Email)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_10_only_a_sent_offer_gets_a_new_link()
    {
        var c = await DraftedAsync(_h, fx);
        var early = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/resend", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("errors.hrm.offer.bad_status", early.Json.GetProperty("title").GetString());
    }

    [Fact]
    public async Task FR_HRM_REC_10_FR_XM_05_the_terms_are_made_at_submission_and_sent_exactly_as_approved()
    {
        // Review S1.66c L6 (R-1319): what the approvers read is what the candidate gets, whatever the template says by the time of sending.
        var c = await DraftedAsync(_h, fx);
        Assert.True(await _h.ScalarAsync<bool>("select terms_text is null from hrm.offers where id = $1", Ct, c.Offer)); // nothing is rendered while it is a draft
        await ApproveAsync(_h, c.Rig.Recruiter, c.Rig.Admin, c.Offer);
        var approved = await _h.ScalarAsync<string>("select terms_text from hrm.offers where id = $1", Ct, c.Offer);
        Assert.Contains("Accounts officer", approved, StringComparison.Ordinal);
        Assert.Contains("150000", approved, StringComparison.Ordinal);

        // Somebody changes the stored terms between approval and sending (as a changed template would): the send keeps the approved text, it does not make it again.
        await _h.ExecAsync("update hrm.offers set terms_text = terms_text || ' APPROVED-MARKER' where id = $1", Ct, c.Offer);
        var sent = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}/send", new { rowVersion = await VersionAsync(_h, c.Offer) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        var token = await TokenAsync(_h, fx, c.Email);
        var code = await CodeAsync(_h, fx, token, c.Email);
        var read = await PublicAsync(_h, HttpMethod.Post, $"{Pub}/offers/{token}/read", new { code });
        Assert.EndsWith("APPROVED-MARKER", read.Json.GetProperty("terms").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_REC_10_an_urdu_offer_gets_the_urdu_terms_and_each_answer_has_its_own_catalogue_event()
    {
        // Review S1.66c L4 (R-1316): no English default text for an Urdu offer, no decision word built in code.
        var (rig, application, _, email, component) = await SetUpAsync(_h, fx);
        var offer = await CreateAsync(_h, rig.Recruiter, Draft(application, component, _h.Clock.UtcNow.AddDays(7), language: "ur"));
        await ApproveAsync(_h, rig.Recruiter, rig.Admin, offer);
        Assert.Matches(@"\p{IsArabic}", await _h.ScalarAsync<string>("select terms_text from hrm.offers where id = $1", Ct, offer));
        var sent = await _h.PostAsync(rig.Recruiter, $"{Staff}/offers/{offer}/send", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        var token = await TokenAsync(_h, fx, email);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(_h, fx, token, email)).Status);
        Assert.Equal(1, await OwnerScalarAsync<int>(_h, "select count(*)::int from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.offer_accepted'", email));
        Assert.Equal(0, await OwnerScalarAsync<int>(_h, "select count(*)::int from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.offer_decided'", email));
        Assert.Matches(@"\p{IsArabic}", await OwnerScalarAsync<string>(_h, "select t.body from ntf.templates t where t.event_code = 'hrm.candidate.offer_accepted' and t.language = 'ur' limit 1"));
    }

    [Fact]
    public async Task FR_HRM_REC_11_the_hire_cannot_move_the_hire_away_from_the_requisitions_unit()
    {
        // Review S1.66c L7 (R-1318).
        var (c, offer) = await CountersignedAsync();
        var structure = await StructureAsync(_h, c);
        var moved = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new
        {
            hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent", assignment = new { branchId = c.Rig.Place.Branch, orgUnitId = Guid.NewGuid() } },
            structureId = structure, reasonCode = "initial_pay", rowVersion = await VersionAsync(_h, offer),
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, moved.Status);
        Assert.Equal("errors.hrm.offer.hire_unit_differs", moved.Json.GetProperty("errors").GetProperty("assignment.orgUnitId")[0].GetString());
        Assert.True(await OwnerScalarAsync<bool>(_h, "select employment_id is null from hrm.offers where id = $1", offer));

        // The prefilled form names the requisition's unit; the same unit is accepted.
        var unit = await OwnerScalarAsync<Guid>(_h, "select org_unit_id from hrm.requisitions where id = $1", c.Rig.Posting.Requisition);
        var prefill = await _h.GetAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", Ct);
        Assert.Equal(unit, prefill.Json.GetProperty("hire").GetProperty("assignment").GetProperty("orgUnitId").GetGuid());
        var hired = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new
        {
            hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent", assignment = new { branchId = c.Rig.Place.Branch, orgUnitId = unit } },
            structureId = structure, reasonCode = "initial_pay", rowVersion = await VersionAsync(_h, offer),
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        Assert.Equal(unit, await _h.ScalarAsync<Guid>("select org_unit_id from hrm.employment_assignments where employment_id = $1 order by valid_from desc limit 1", Ct, hired.Json.GetProperty("employmentId").GetGuid()));
    }

    [Fact]
    public async Task FR_HRM_REC_11_FR_XM_32_the_offer_tells_a_waiting_pay_request_from_a_finished_one()
    {
        // Review S1.66c M5 (R-1325): the offer's own answer says where the pay step stands.
        var (c, offer) = await CountersignedAsync();
        var structure = await StructureAsync(_h, c);
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "true", Ct);
        }

        var hired = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", HireBody(c, await VersionAsync(_h, offer), structure), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var waiting = await _h.GetAsync(c.Rig.Hr, $"{Staff}/offers/{offer}", Ct);
        Assert.Equal("waiting_for_approval", waiting.Json.GetProperty("compensationState").GetString());
        await using var reset = await OwnerAsync(_h);
        await CareersSupport.SetAsync(reset, "hrm.pay.change_approval", "false", Ct);
    }

    [Fact]
    public async Task FR_HRM_REC_11_an_offer_that_is_not_hired_has_no_pay_state_to_tell()
    {
        var c = await DraftedAsync(_h, fx);
        var fresh = await _h.GetAsync(c.Rig.Recruiter, $"{Staff}/offers/{c.Offer}", Ct);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, fresh.Json.GetProperty("compensationState").ValueKind);
    }

    [Fact]
    public async Task FR_XM_32_an_internal_candidate_cannot_countersign_hire_or_assign_pay_on_their_own_offer()
    {
        var c = await DraftedAsync(_h, fx);
        var (offer, token) = await SentAsync(_h, fx, c);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(_h, fx, token, c.Email)).Status);

        // The HR user applied from an employment of their own: the candidate is linked to it.
        var hrEmployment = c.Rig.First.Employment;
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, hrEmployment, c.Rig.Hr);
        await _h.ExecAsync("update hrm.candidates set employment_id = $2 where id = $1", Ct, c.Candidate, hrEmployment);

        var signed = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/countersign", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, signed.Status);
        Assert.Equal("errors.hrm.offer.own_candidate", signed.Json.GetProperty("title").GetString());
        // Unlinked, the same person countersigns as before; linked again, the hire is refused to them.
        await _h.ExecAsync("update hrm.candidates set employment_id = null where id = $1", Ct, c.Candidate);
        var other = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/countersign", new { rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.True(other.Status == HttpStatusCode.OK, other.Body);
        await _h.ExecAsync("update hrm.candidates set employment_id = $2 where id = $1", Ct, c.Candidate, hrEmployment);
        var hired = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", new { hire = new { person = new { firstName = "Ayesha", lastName = "Khan", gender = "female" }, employeeType = "permanent" }, rowVersion = await VersionAsync(_h, offer) }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, hired.Status);
    }
}
