#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using Erp.Hrm.Application.Recruitment;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The public careers page through the real API, file store, scanner double and PostgreSQL (slice S1.66a; FR-HRM-REC-03, REC-04, REC-05, BR-12, D-02; the hardening
/// list of Build item 5): consent and an e-mailed code before anything is stored, the same "not found" for every posting the page does not show, the hidden
/// field, the form token's age, rate limits per address, infected and disguised files refused, the candidate's own pages by a session header, and staff reads.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-03")]
public sealed class CareersTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string B = CareersSupport.Base;
    private AccessHarness _h = null!;
    private Guid _company;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Host => TenancyFixture.HostOf(_h.Code);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await using var c = await _h.OwnerAsync(ct: Ct);
        await CareersSupport.EnableAsync(c, Ct);
        _company = await _h.CompanyAsync(Ct);
        var (unit, _) = await Employments.EmploymentTestSupport.PlaceAsync(_h, _company, Ct);
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, unit);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<CareersReply> Send(HttpMethod method, string path, object? json = null, HttpContent? content = null, string? address = null, string? session = null, string? token = null) =>
        CareersSupport.SendAsync(_h.App, Host, method, path, json, content, address, session, token, ct: Ct);

    private async Task<CareersPosting> PostingAsync(string status = "published", DateTimeOffset? closesAt = null)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        return await CareersSupport.PostingAsync(c, _company, Ct, status, "Careers test " + Guid.NewGuid().ToString("N")[..8], closesAt);
    }

    /// <summary>The form's token, then a few seconds later (a person fills the form) a code to the address.</summary>
    private async Task<(string Token, string Code)> PrepareAsync(CareersPosting p, string email, string address = "198.51.100.20")
    {
        var form = await Send(HttpMethod.Get, $"{B}/postings/{p.PublicId}/form", address: address);
        Assert.True(form.Status == HttpStatusCode.OK, form.Body);
        var token = form.Json.GetProperty("formToken").GetString()!;
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var asked = await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "apply", @for = p.PublicId, formToken = token }, address: address);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using var c = await _h.OwnerAsync(ct: Ct);
        return (token, await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct));
    }

    private static object Data(CareersPosting p, string email, string code, string token, bool answer = true, bool pool = false, string? website = null) => new
    {
        firstName = "Ayesha", lastName = "Khan", email, phone = "+92 300 1234567", city = "Lahore", nationalIdKind = "test_id", nationalId = "TEST-1234-56789",
        profile = new { education = new[] { "BCom" }, experience = new[] { "2 years audit" }, skills = new[] { "Excel" } },
        answers = new Dictionary<string, object> { [p.Question.ToString()] = answer },
        consentProcess = true, consentPool = pool, noticeVersion = CareersSupport.NoticeVersion, code, formToken = token, website,
    };

    private static string Email() => "cand-" + Guid.NewGuid().ToString("N")[..10] + "@example.test";

    [Fact]
    public async Task FR_HRM_REC_03_REC_04_BR_12_an_application_is_stored_only_after_consent_and_the_emailed_code_with_its_answers_file_and_knockout()
    {
        var p = await PostingAsync();
        var site = await Send(HttpMethod.Get, B);
        Assert.True(site.Status == HttpStatusCode.OK, site.Body);
        Assert.Equal(CareersSupport.NoticeVersion, site.Json.GetProperty("noticeVersion").GetString());
        Assert.Equal("no-store", site.Raw!.Headers.CacheControl!.ToString());

        var list = await Send(HttpMethod.Get, $"{B}/postings?search=" + Uri.EscapeDataString(p.Title));
        Assert.Contains(p.PublicId, list.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(p.Posting.ToString(), list.Body, StringComparison.Ordinal); // only the public id leaves the server
        Assert.Equal("public, max-age=60", list.Raw!.Headers.CacheControl!.ToString());

        var email = Email();
        var form = await Send(HttpMethod.Get, $"{B}/postings/{p.PublicId}/form");
        var token = form.Json.GetProperty("formToken").GetString()!;

        // A form sent at once (a script) is refused: a person needs a few seconds.
        var tooFast = await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "apply", @for = p.PublicId, formToken = token });
        Assert.Equal("errors.hrm.careers.form_expired", tooFast.Title);
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "apply", @for = p.PublicId, formToken = token })).Status);
        await using var c = await _h.OwnerAsync(ct: Ct);
        var code = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct);

        // No consent, an old notice, a wrong code: nothing is stored.
        var noConsent = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(new { email, code, formToken = token, consentProcess = false, noticeVersion = CareersSupport.NoticeVersion }, ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.Equal("errors.hrm.careers.consent_required", noConsent.Title);
        var oldNotice = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(new { email, code, formToken = token, consentProcess = true, noticeVersion = "old" }, ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.Equal("errors.hrm.careers.notice_changed", oldNotice.Title);
        var wrong = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code == "000000" ? "111111" : "000000", token), ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.Equal("errors.hrm.careers.code_invalid", wrong.Title);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, p.Posting));
        var emailHash = await CareersSupport.EmailHashAsync(fx, _h.Code, email, Ct);
        Assert.Equal(1, await AccessHarness.ScalarAsync<int>(c, "select attempts from hrm.candidate_verifications where email_hash = $1 order by created_at desc limit 1", Ct, emailHash));

        var applied = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token, answer: false, pool: true), ("resume", "My CV.pdf", CareersSupport.Pdf())));
        Assert.True(applied.Status == HttpStatusCode.Accepted, applied.Body);
        Assert.DoesNotContain("id", applied.Body, StringComparison.Ordinal); // the answer names nothing

        var candidate = await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where posting_id = $1", Ct, p.Posting);
        Assert.Equal("ayesha khan", await AccessHarness.ScalarAsync<string>(c, "select lower(first_name || ' ' || last_name) from hrm.candidates where id = $1", Ct, candidate));
        Assert.Equal(email, await AccessHarness.ScalarAsync<string>(c, "select email from hrm.candidates where id = $1", Ct, candidate));
        Assert.Equal("6789", await AccessHarness.ScalarAsync<string>(c, "select national_id_last4 from hrm.candidates where id = $1", Ct, candidate));
        Assert.Equal(0, await AccessHarness.ScalarAsync<int>(c, "select position(convert_to('1234', 'UTF8') in national_id) from hrm.candidates where id = $1", Ct, candidate)); // sealed
        Assert.True(await AccessHarness.ScalarAsync<bool>(c, "select email_verified_at is not null from hrm.candidate_accounts where candidate_id = $1", Ct, candidate));
        Assert.Equal("process_application,talent_pool", await AccessHarness.ScalarAsync<string>(c, "select string_agg(kind, ',' order by kind) from hrm.candidate_consents where candidate_id = $1 and action = 'given' and notice_version = $2", Ct, candidate, CareersSupport.NoticeVersion));
        Assert.True(await AccessHarness.ScalarAsync<bool>(c, "select review_needed and knockout is not null and status = 'active' from hrm.applications where posting_id = $1", Ct, p.Posting)); // a knockout asks a recruiter; it never rejects
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.application_files f join hrm.applications a on a.id = f.application_id where a.posting_id = $1 and f.kind = 'resume'", Ct, p.Posting));
        Assert.Equal(SystemUser, await AccessHarness.ScalarAsync<Guid>(c, "select created_by from hrm.applications where posting_id = $1", Ct, p.Posting));
        Assert.True(await AccessHarness.ScalarAsync<bool>(c, "select consumed_at is not null from hrm.candidate_verifications where email_hash = $1 order by created_at desc limit 1", Ct, emailHash));

        // The confirmation names the posting only.
        var confirmation = await AccessHarness.ScalarAsync<string>(c, "select payload::text from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.application_received'", Ct, email);
        Assert.Contains(p.Title, confirmation, StringComparison.Ordinal);
        Assert.DoesNotContain("Ayesha", confirmation, StringComparison.Ordinal);
        // FR-HRM-NTF-02, part G12 (B52): the recruiter's notice carries the posting only, nothing about the candidate.
        var toldRecruiter = await AccessHarness.ScalarAsync<string>(c, "select payload::text from hrm.outbox_messages where event_type = 'hrm.rec.new_application' and aggregate_id = (select id from hrm.applications where posting_id = $1)", Ct, p.Posting);
        Assert.Contains(p.Title, toldRecruiter, StringComparison.Ordinal);
        Assert.DoesNotContain("Ayesha", toldRecruiter, StringComparison.Ordinal);
        Assert.DoesNotContain(email, toldRecruiter, StringComparison.Ordinal);

        // Applying twice to one posting is refused with a friendly message (a new code first).
        var (token2, code2) = await PrepareAsync(p, email);
        var twice = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code2, token2), ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.Equal(HttpStatusCode.Conflict, twice.Status);
        Assert.Equal("errors.hrm.careers.already_applied", twice.Title);

        // Staff see the application in the review queue with the candidate's details, within their scope; the sealed number only through the logged reveal.
        var recruiter = await _h.UserAsync(Ct, null, "recruiter");
        var queue = await _h.GetAsync(recruiter, $"/api/hrm/recruitment/applications?postingId={p.Posting}&reviewNeeded=true", Ct);
        Assert.True(queue.Status == HttpStatusCode.OK, queue.Body);
        Assert.Contains("Ayesha", queue.Body, StringComparison.Ordinal);
        var detail = await _h.GetAsync(recruiter, $"/api/hrm/recruitment/candidates/{candidate}", Ct);
        Assert.DoesNotContain("TEST-1234-56789", detail.Body, StringComparison.Ordinal);
        var reveal = await _h.PostAsync(recruiter, $"/api/hrm/recruitment/candidates/{candidate}/national-id/reveal", null, Ct);
        Assert.Equal("TEST-1234-56789", reveal.Json.GetProperty("value").GetString());
        Assert.True(await AccessHarness.ScalarAsync<long>(c, "select count(*) from aud.access_log where entity_id = $1 and entity_type = 'hrm.candidates'", Ct, candidate) >= 1);
        var application = await AccessHarness.ScalarAsync<Guid>(c, "select id from hrm.applications where posting_id = $1", Ct, p.Posting);
        var kept = await _h.PostAsync(recruiter, $"/api/hrm/recruitment/applications/{application}/review", new { decision = "reject", reason = "No degree", rowVersion = 1 }, Ct);
        Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
        Assert.Equal("rejected", kept.Json.GetProperty("status").GetString());
    }

    private static readonly Guid SystemUser = Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;

    [Fact]
    public async Task FR_HRM_REC_03_a_number_answer_that_reads_two_ways_is_refused_and_nothing_is_stored()
    {
        var p = await PostingAsync();
        var question = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(ct: Ct);
        await CareersSupport.ExecAsync(c, """
            insert into hrm.posting_questions (id, posting_id, sort_order, kind, required, text_i18n, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 2, 'number', false, '{"en":"Expected salary","ur":"متوقع تنخواہ"}'::jsonb, now(), $3, now(), $3, 1)
            """, Ct, question, p.Posting, SystemUser);
        var email = Email();
        var (token, code) = await PrepareAsync(p, email);
        object With(string typed) => new
        {
            firstName = "Ayesha", lastName = "Khan", email, profile = new { education = Array.Empty<string>(), experience = Array.Empty<string>(), skills = Array.Empty<string>() },
            answers = new Dictionary<string, object> { [p.Question.ToString()] = true, [question.ToString()] = typed },
            consentProcess = true, consentPool = false, noticeVersion = CareersSupport.NoticeVersion, code, formToken = token,
        };
        var refused = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(With("1,5"), ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
        Assert.Contains("answers." + question, refused.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, p.Posting));

        var taken = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(With("1.5"), ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.True(taken.Status == HttpStatusCode.Accepted, taken.Body);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, p.Posting));
    }

    [Fact]
    public async Task FR_HRM_REC_03_every_posting_the_page_does_not_show_answers_the_same_not_found()
    {
        var draft = await PostingAsync("draft");
        var closed = await PostingAsync("closed");
        var expired = await PostingAsync(closesAt: _h.Clock.UtcNow.AddMinutes(-1));
        var shown = await PostingAsync();
        await _h.ExecAsync("update hrm.job_postings set internal_only = true where id = $1", Ct, (await PostingAsync()).Posting);
        var internalId = await _h.ScalarAsync<string>("select public_id from hrm.job_postings where internal_only order by created_at desc limit 1", Ct);
        var answers = new List<(HttpStatusCode, string)>();
        foreach (var id in new[] { draft.PublicId, closed.PublicId, expired.PublicId, internalId, Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()), "not-an-id", shown.Posting.ToString() })
        {
            var reply = await Send(HttpMethod.Get, $"{B}/postings/{Uri.EscapeDataString(id)}");
            answers.Add((reply.Status, reply.Body.Replace(reply.Json.TryGetProperty("traceId", out var t) ? t.GetString()! : "\u0000", string.Empty, StringComparison.Ordinal)));
        }

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.NotFound, a.Item1));
        Assert.Single(answers.Select(a => a.Item2).Distinct());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"{B}/postings/{shown.PublicId}")).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_02_the_description_is_sanitised_again_on_every_public_output()
    {
        var p = await PostingAsync();
        await _h.ExecAsync("update hrm.job_postings set description = '<p onmouseover=\"x()\">Hi</p><script>alert(1)</script><img src=x onerror=alert(2)>' where id = $1", Ct, p.Posting);
        var reply = await Send(HttpMethod.Get, $"{B}/postings/{p.PublicId}");
        Assert.Equal("<p>Hi</p>", reply.Json.GetProperty("description").GetString());
        var list = await Send(HttpMethod.Get, $"{B}/postings?search=" + Uri.EscapeDataString(p.Title));
        Assert.DoesNotContain("script", list.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", list.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FR_HRM_REC_03_the_hidden_field_stores_nothing_and_infected_or_disguised_files_stop_the_application()
    {
        var p = await PostingAsync();
        var email = Email();
        var (token, code) = await PrepareAsync(p, email);
        await using var c = await _h.OwnerAsync(ct: Ct);

        var bot = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token, website: "http://spam"), ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.Equal(HttpStatusCode.Accepted, bot.Status); // the bot learns nothing
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, p.Posting));

        var disguised = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token), ("resume", "cv.pdf", Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>"))));
        Assert.Equal(HttpStatusCode.BadRequest, disguised.Status);
        Assert.Contains("errors.hrm.careers.file_type", disguised.Body, StringComparison.Ordinal);

        var filesBefore = await AccessHarness.ScalarAsync<long>(c, "select count(*) from doc.files where owner_type = 'hrm.applications' and status not in ('deleted', 'purged')", Ct);
        var infected = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token), ("resume", "cv.pdf", CareersSupport.Pdf("X5O!P%@AP EICAR test"))));
        Assert.Equal(HttpStatusCode.BadRequest, infected.Status);
        Assert.Equal("errors.hrm.careers.file_rejected", infected.Title);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, p.Posting));
        Assert.Equal(filesBefore, await AccessHarness.ScalarAsync<long>(c, "select count(*) from doc.files where owner_type = 'hrm.applications' and status not in ('deleted', 'purged')", Ct));

        await CareersSupport.SetAsync(c, "hrm.rec.upload_max_mb", "1", Ct);
        try
        {
            // Review S1.66 M2: a file over the customer's limit is refused while the body is read (413), before anything else is looked at.
            var big = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token), ("resume", "cv.pdf", CareersSupport.Pdf(new string('x', 1_200_000)))));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);
            Assert.Contains("errors.hrm.careers.file_too_large", big.Body, StringComparison.Ordinal);

            // An unknown posting is answered "not found" before the body is looked at, whatever its size.
            var unknown = await Send(HttpMethod.Post, $"{B}/postings/{new string('a', 32)}/applications", content: CareersSupport.Form(Data(p, email, code, token), ("resume", "cv.pdf", CareersSupport.Pdf(new string('x', 7_000_000)))));
            Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        }
        finally
        {
            await CareersSupport.SetAsync(c, "hrm.rec.upload_max_mb", "5", Ct);
        }

        // The code survived the refusals (nothing was stored) and still works once.
        var applied = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token), ("resume", "cv.pdf", CareersSupport.Pdf())));
        Assert.True(applied.Status == HttpStatusCode.Accepted, applied.Body);
    }

    [Fact]
    public async Task FR_HRM_REC_03_calls_over_the_limit_of_an_address_are_refused_while_other_addresses_go_on_and_the_switch_closes_the_page()
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await CareersSupport.SetAsync(c, "hrm.rec.public_rate_per_minute", "5", Ct);
        try
        {
            var statuses = new List<HttpStatusCode>();
            for (var i = 0; i < 7; i++)
            {
                statuses.Add((await Send(HttpMethod.Get, B, address: "192.0.2.44")).Status);
            }

            Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.OK));
            var refused = await Send(HttpMethod.Get, B, address: "192.0.2.44");
            Assert.Equal((HttpStatusCode)429, refused.Status);
            Assert.NotNull(refused.Raw!.Headers.RetryAfter);
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "192.0.2.45")).Status);
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.public_rate_windows where position(convert_to('192.0.2.44', 'UTF8') in key_hash) > 0", Ct)); // the address is never stored
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, B, address: "192.0.2.44")).Status); // a new minute
        }
        finally
        {
            await CareersSupport.SetAsync(c, "hrm.rec.public_rate_per_minute", "10000", Ct);
        }

        await CareersSupport.SetAsync(c, "hrm.rec.careers_enabled", "false", Ct);
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, B)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"{B}/postings")).Status);
        }
        finally
        {
            await CareersSupport.SetAsync(c, "hrm.rec.careers_enabled", "true", Ct);
        }

        await CareersSupport.SetAsync(c, "hrm.rec.privacy_notice_version", "\"\"", Ct);
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, B)).Status); // no notice: closed
        }
        finally
        {
            await CareersSupport.SetAsync(c, "hrm.rec.privacy_notice_version", System.Text.Json.JsonSerializer.Serialize(CareersSupport.NoticeVersion), Ct);
        }
    }

    [Fact]
    public async Task FR_HRM_REC_03_BR_12_a_candidate_signs_in_with_a_code_follows_and_withdraws_gives_and_withdraws_pool_consent_and_wrong_codes_lock()
    {
        var p = await PostingAsync();
        var email = Email();
        var (token, code) = await PrepareAsync(p, email);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, email, code, token), ("resume", "cv.pdf", CareersSupport.Pdf())))).Status);
        await using var c = await _h.OwnerAsync(ct: Ct);

        // An address without an account gets the same answer and no e-mail (no enumeration).
        var site = await Send(HttpMethod.Get, B);
        var account = site.Json.GetProperty("accountToken").GetString()!;
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var stranger = "nobody-" + Guid.NewGuid().ToString("N")[..8] + "@example.test";
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/codes", new { email = stranger, purpose = "sign_in", @for = "account", formToken = account })).Status);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from ntf.outbound_messages where recipient = $1", Ct, stranger));

        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "sign_in", @for = "account", formToken = account })).Status);
        var signInCode = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct);
        var session = await Send(HttpMethod.Post, $"{B}/session", new { email, code = signInCode, formToken = account });
        Assert.True(session.Status == HttpStatusCode.OK, session.Body);
        var s = session.Json.GetProperty("session").GetString()!;

        // A staff token sent along changes nothing: the page acts as the system and reads the candidate only by the session header.
        var me = await Send(HttpMethod.Get, $"{B}/me", session: s, token: _h.Token(await _h.UserAsync(Ct, null, "hr_admin")));
        Assert.True(me.Status == HttpStatusCode.OK, me.Body);
        Assert.Equal("no-store", me.Raw!.Headers.CacheControl!.ToString());
        Assert.Contains(p.Title, me.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("knockout", me.Body, StringComparison.Ordinal); // internal review reasons are not the candidate's page
        var application = me.Json.GetProperty("applications")[0].GetProperty("id").GetGuid();
        Assert.Equal("received", me.Json.GetProperty("applications")[0].GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{B}/me/talent-pool", new { action = "give", noticeVersion = CareersSupport.NoticeVersion }, session: s)).Status);
        var withdrawn = await Send(HttpMethod.Post, $"{B}/me/talent-pool", new { action = "withdraw", noticeVersion = CareersSupport.NoticeVersion }, session: s);
        Assert.False(withdrawn.Json.GetProperty("given").GetBoolean());
        Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.candidate_consents x join hrm.applications a on a.candidate_id = x.candidate_id where a.id = $1 and x.kind = 'talent_pool'", Ct, application)); // appended, never changed

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{B}/me/applications/{application}/withdraw", new { }, session: s)).Status);
        Assert.Equal("withdrawn", await AccessHarness.ScalarAsync<string>(c, "select status from hrm.applications where id = $1", Ct, application));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"{B}/me/applications/{Guid.NewGuid()}/withdraw", new { }, session: s)).Status);

        // A tampered session and a signed-out one are refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, $"{B}/me", session: s[..^2] + (s[^1] == 'A' ? "BB" : "AA"))).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"{B}/session", session: s)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, $"{B}/me", session: s)).Status);

        // Wrong codes lock the address for a while (review S1.66 M1): the lock answers exactly as a wrong code does, even to the right code of a new e-mail, and it
        // ends no open session; a quarter of an hour later the right code works again.
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "sign_in", @for = "account", formToken = account })).Status);
        var opened = await Send(HttpMethod.Post, $"{B}/session", new { email, code = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct), formToken = account });
        Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        var live = opened.Json.GetProperty("session").GetString()!;
        for (var i = 0; i < 5; i++)
        {
            var wrong = await Send(HttpMethod.Post, $"{B}/session", new { email, code = "000000", formToken = account });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
            Assert.Equal("errors.hrm.careers.code_invalid", wrong.Title);
        }

        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "sign_in", @for = "account", formToken = account })).Status);
        var real = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct);
        var locked = await Send(HttpMethod.Post, $"{B}/session", new { email, code = real, formToken = account });
        Assert.Equal(HttpStatusCode.BadRequest, locked.Status);
        Assert.Equal("errors.hrm.careers.code_invalid", locked.Title);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"{B}/me", session: live)).Status); // the candidate's open session goes on
        _h.Clock.Advance(TimeSpan.FromMinutes(RecruitmentRules.SignInLockMinutes));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "sign_in", @for = "account", formToken = await AccountTokenAsync() })).Status);
        var again = await Send(HttpMethod.Post, $"{B}/session", new { email, code = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct), formToken = await AccountTokenAsync() });
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
    }

    private async Task<string> AccountTokenAsync()
    {
        var site = await Send(HttpMethod.Get, B);
        var token = site.Json.GetProperty("accountToken").GetString()!;
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        return token;
    }

    [Fact]
    public async Task FR_HRM_REC_03_BR_12_sign_in_codes_and_wrong_codes_answer_alike_for_an_address_that_applied_and_one_that_did_not()
    {
        // Review S1.66 M1: six code requests and six wrong codes give the same answers for an address with an application and for one without.
        var p = await PostingAsync();
        var known = Email();
        var (token, code) = await PrepareAsync(p, known);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: CareersSupport.Form(Data(p, known, code, token), ("resume", "cv.pdf", CareersSupport.Pdf())))).Status);
        var unknown = Email();
        var account = await AccountTokenAsync();
        foreach (var address in new[] { known, unknown })
        {
            var codes = new List<HttpStatusCode>();
            var signIns = new List<(HttpStatusCode, string?)>();
            for (var i = 0; i < 6; i++)
            {
                codes.Add((await Send(HttpMethod.Post, $"{B}/codes", new { email = address, purpose = "sign_in", @for = "account", formToken = account }, address: "198.51.100.61")).Status);
                var wrong = await Send(HttpMethod.Post, $"{B}/session", new { email = address, code = "000000", formToken = account }, address: "198.51.100.61");
                signIns.Add((wrong.Status, wrong.Title));
            }

            Assert.Equal([.. Enumerable.Repeat(HttpStatusCode.Accepted, 5), (HttpStatusCode)429], codes);
            Assert.All(signIns, x => Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.careers.code_invalid"), x));
        }
    }

    [Fact]
    public async Task FR_HRM_REC_04_R_611_candidate_fields_are_decided_per_application_by_the_roles_whose_scope_covers_it()
    {
        // Review S1.66 M3: a user with a masked "hiring panel" role for one unit and an unmasked role for another sees the panel unit's candidates masked
        // and the other unit's in full, also in the lists without a company filter.
        var p = await PostingAsync();
        await using var c = await _h.OwnerAsync(ct: Ct);
        var panelUnit = await AccessHarness.ScalarAsync<Guid>(c, "select org_unit_id from hrm.job_postings where id = $1", Ct, p.Posting);
        var (otherUnit, _) = await Employments.EmploymentTestSupport.PlaceAsync(_h, _company, Ct);
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, otherUnit);
        async Task<(Guid Candidate, string Email)> CandidateInAsync(Guid unit)
        {
            var id = Guid.CreateVersion7();
            var email = Email();
            await AccessHarness.ExecAsync(c, """
                insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, 'Mask', 'Test', $2, $3, 'careers_page', now(), now(), $4, now(), $4, 1)
                """, Ct, id, email, Guid.NewGuid().ToByteArray(), SystemUser);
            await AccessHarness.ExecAsync(c, """
                insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, p.company_id, $2, p.id, p.requisition_id, $3, 'careers_page', now(), false, 'active', now(), $4, now(), $4, 1 from hrm.job_postings p where p.id = $5
                """, Ct, Guid.CreateVersion7(), id, unit, SystemUser, p.Posting);
            return (id, email);
        }

        var panel = await CandidateInAsync(panelUnit);
        var open = await CandidateInAsync(otherUnit);
        string[] reads = ["hrm.candidates.read", "hrm.applications.read"];
        var panelRole = await _h.RoleAsync(Ct, reads, [("hrm.applications", await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { panelUnit } }, Ct))], [("hrm.candidates", "class:personal", "masked")]);
        var openRole = await _h.RoleAsync(Ct, reads, [("hrm.applications", await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { otherUnit } }, Ct))]);
        var user = await _h.UserAsync(Ct);
        var from = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(-2);
        await _h.AssignAsync(user, panelRole, null, from, null, Ct);
        await _h.AssignAsync(user, openRole, null, from, null, Ct);

        var list = await _h.GetAsync(user, "/api/hrm/recruitment/candidates?pageSize=100&search=Mask", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var items = list.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid());
        Assert.NotEqual(panel.Email, items[panel.Candidate].GetProperty("email").GetString());
        Assert.Equal(open.Email, items[open.Candidate].GetProperty("email").GetString());
        Assert.NotEqual(panel.Email, (await _h.GetAsync(user, $"/api/hrm/recruitment/candidates/{panel.Candidate}", Ct)).Json.GetProperty("email").GetString());
        Assert.Equal(open.Email, (await _h.GetAsync(user, $"/api/hrm/recruitment/candidates/{open.Candidate}", Ct)).Json.GetProperty("email").GetString());
    }

    [Fact]
    public void FR_HRM_REC_03_the_call_limit_counts_an_IPv6_caller_by_its_64_network()
    {
        // Review S1.66 L8: one subscriber usually holds a whole /64, so every address in it shares one window; IPv4 (also written as IPv6) counts as it is.
        var key = Erp.Hrm.Infrastructure.Recruitment.CareersGate.AddressKey;
        Assert.Equal(key("2001:db8:1:2:aaaa::1"), key("2001:db8:1:2:bbbb:cccc:dddd:9"));
        Assert.NotEqual(key("2001:db8:1:2::1"), key("2001:db8:1:3::1"));
        Assert.Equal("198.51.100.7", key("::ffff:198.51.100.7"));
        Assert.Equal("198.51.100.7", key("198.51.100.7"));
    }
}
