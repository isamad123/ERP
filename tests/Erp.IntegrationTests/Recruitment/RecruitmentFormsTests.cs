#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// What the recruitment forms offer and the texts HR writes itself (G15, CR-245, R-3533 to R-3536; FR-HRM-REC-01 to -03, -05, -10): the choices and the templates, the message to somebody who was not
/// chosen, the careers page in the company's own words, and the count of people behind a hiring request. Every step is done by a shipped role, each held by another person.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-02")]
public sealed class RecruitmentFormsTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Templates = Staff + "/templates";

    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public async ValueTask DisposeAsync()
    {
        await using var c = await OwnerAsync(_h);
        foreach (var (key, value) in new[] { ("hrm.rec.rejection_message", "true"), ("hrm.rec.careers_intro_en", "\"\""), ("hrm.rec.careers_intro_ur", "\"\""), ("hrm.rec.careers_group", "\"none\"") })
        {
            await CareersSupport.SetAsync(c, key, value, Ct);
        }
    }

    private async Task SetAsync(string key, string json)
    {
        await using var c = await OwnerAsync(_h);
        await CareersSupport.SetAsync(c, key, json, Ct);
    }

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task FR_HRM_REC_02_FR_HRM_REC_10_G15_hr_writes_the_templates_and_a_recruiter_only_picks_them_by_name()
    {
        var admin = await _h.UserAsync(Ct, null, "hr_admin");
        var recruiter = await _h.UserAsync(Ct, null, "recruiter");
        var code = Code("advert_");
        var body = new { kind = "posting", code, name = new { en = "Shop staff", ur = "دکان کا عملہ" }, textEn = "<h3>The work</h3><p onclick=\"x()\">Serve <b>people</b></p><script>steal()</script>", textUr = "" };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(recruiter, Templates, body, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(recruiter, Templates, Ct)).Status);

        // Nothing but the simple formatting the sanitiser knows is kept (R-695).
        var made = await _h.PostAsync(admin, Templates, body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.DoesNotContain("script", made.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", made.Body, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("<h3>The work</h3>", made.Json.GetProperty("textEn").GetString(), StringComparison.Ordinal);

        // The recruiter gets names and languages, never a text to look through, and the kinds of job by name.
        var choices = await _h.GetAsync(recruiter, Staff + "/choices", Ct);
        Assert.True(choices.Status == HttpStatusCode.OK, choices.Body);
        var mine = choices.Json.GetProperty("templates").GetProperty("posting").EnumerateArray().Single(t => t.GetProperty("code").GetString() == code);
        Assert.Equal("Shop staff", mine.GetProperty("name").GetProperty("en").GetString());
        Assert.Equal(["en"], mine.GetProperty("languages").EnumerateArray().Select(l => l.GetString()));
        Assert.DoesNotContain("Serve", choices.Body, StringComparison.Ordinal);
        Assert.Contains(choices.Json.GetProperty("employmentTypes").EnumerateArray(), t => t.GetProperty("code").GetString() == "permanent" && t.GetProperty("name").GetProperty("ur").GetString()!.Length > 0);

        // An advert made from it starts with its text; a template switched off is offered no more, and what was made stays.
        var rig = await PartBRig.CreateAsync(_h);
        var advert = await _h.PostAsync(rig.Recruiter, Staff + "/postings", new { requisitionId = rig.Posting.Requisition, templateCode = code }, Ct);
        Assert.True(advert.Status == HttpStatusCode.Created, advert.Body);
        Assert.Contains("The work", advert.Json.GetProperty("description").GetString(), StringComparison.Ordinal);
        var id = made.Json.GetProperty("id").GetGuid();
        var off = await _h.PutAsync(admin, $"{Templates}/{id}", new { kind = "posting", name = new { en = "Shop staff" }, textEn = "<p>New words</p>", textUr = "<p>نئے الفاظ</p>", isActive = false, rowVersion = made.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        Assert.Equal("<p>نئے الفاظ</p>", off.Json.GetProperty("textUr").GetString());
        Assert.DoesNotContain(code, (await _h.GetAsync(recruiter, Staff + "/choices", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(code, (await _h.GetAsync(admin, Templates, Ct)).Body, StringComparison.Ordinal);

        // Somebody else's change is not overwritten.
        var stale = await _h.PutAsync(admin, $"{Templates}/{id}", new { kind = "posting", name = new { en = "x" }, textEn = "<p>x</p>", textUr = "", rowVersion = made.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-10")]
    public async Task FR_HRM_REC_10_G15_an_offer_text_with_an_unknown_word_is_refused_and_an_offer_in_urdu_names_its_pay_items_in_urdu()
    {
        var admin = await _h.UserAsync(Ct, null, "hr_admin");
        var wrong = await _h.PostAsync(admin, Templates, new { kind = "offer", code = Code("o_"), name = new { en = "Wrong" }, textEn = "Dear {candidate_nam}", textUr = "" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
        Assert.Equal("errors.hrm.template.unknown_word", wrong.Json.GetProperty("errors").GetProperty("textEn")[0].GetString());
        var empty = await _h.PostAsync(admin, Templates, new { kind = "offer", code = Code("o_"), name = new { en = "Empty" }, textEn = " ", textUr = "" }, Ct);
        Assert.Equal("errors.hrm.template.text_required", empty.Json.GetProperty("errors").GetProperty("textEn")[0].GetString());

        var (urdu, english) = (Code("ur_"), Code("en_"));
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(admin, Templates, new { kind = "offer", code = urdu, name = new { en = "Urdu", ur = "اردو" }, textEn = "", textUr = "محترم {candidate_name}، تنخواہ: {lines}" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(admin, Templates, new { kind = "offer", code = english, name = new { en = "English" }, textEn = "Dear {candidate_name}", textUr = "" }, Ct)).Status);

        var (rig, application, _, email, component) = await SetUpAsync(_h, fx);
        object Offer(string template) => new
        {
            applicationId = application, jobTitle = "افسر", startDate = _h.Today.AddDays(40).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), expiresAt = Iso(_h.Clock.UtcNow.AddDays(7)),
            language = "ur", termsTemplateCode = template, lines = new[] { new { componentCode = component, amount = "90000.50", currencyCode = Currency } }, // the page sends the digits typed, never a floating number
        };

        // The form offers the pay items by name with the company's currency, and no amount.
        var items = await _h.GetAsync(rig.Recruiter, $"{Staff}/applications/{application}/pay-items", Ct);
        Assert.True(items.Status == HttpStatusCode.OK, items.Body);
        Assert.Equal(Currency, items.Json.GetProperty("currencyCode").GetString());
        Assert.Equal("Basic", items.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == component).GetProperty("name").GetProperty("en").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(rig.First.User, $"{Staff}/applications/{application}/pay-items", Ct)).Status);

        // A text without words in the offer's language is refused while the offer is written.
        var none = await _h.PostAsync(rig.Recruiter, Staff + "/offers", Offer(english), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
        Assert.True(none.Json.GetProperty("errors").TryGetProperty("termsTemplateCode", out _), none.Body);
        var offer = await CreateAsync(_h, rig.Recruiter, Offer(urdu));
        await ApproveAsync(_h, rig.Recruiter, rig.Admin, offer);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Recruiter, $"{Staff}/offers/{offer}/send", new { rowVersion = await VersionAsync(_h, offer) }, Ct)).Status);
        var terms = await _h.ScalarAsync<string>("select terms_text from hrm.offers where id = $1", Ct, offer);
        Assert.Contains("بنیادی", terms, StringComparison.Ordinal);
        Assert.DoesNotContain(component, terms, StringComparison.Ordinal);
        Assert.Equal(90000.50m, await _h.ScalarAsync<decimal>("select amount from hrm.offer_lines where offer_id = $1", Ct, offer));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.offer_link' and payload ->> 'language' = 'ur'", Ct, email));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-05")]
    public async Task FR_HRM_REC_05_G15_a_rejected_candidate_is_told_without_the_reason_and_only_while_the_company_wants_it()
    {
        var rig = await PartBRig.CreateAsync(_h);
        Task<long> SentAsync(string email) => _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.not_selected'", Ct, email);
        async Task RejectAsync(Guid application)
        {
            var rejected = await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{application}/reject", new { reasonCode = "not_a_fit", reason = "Asks for far too much money", rowVersion = await rig.VersionAsync("applications", application) }, Ct);
            Assert.True(rejected.Status == HttpStatusCode.OK, rejected.Body);
        }

        var (first, _, firstMail) = await rig.ApplyAsync();
        await RejectAsync(first);
        Assert.Equal(1, await SentAsync(firstMail));
        var text = await _h.ScalarAsync<string>("select payload::text from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.not_selected'", Ct, firstMail);
        Assert.Contains(rig.Posting.Title, text, StringComparison.Ordinal);
        Assert.DoesNotContain("money", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not_a_fit", text, StringComparison.Ordinal);

        // The rejection after a knockout answer tells them too; who withdrew themselves is not told that they were not chosen.
        var (second, _, secondMail) = await rig.ApplyAsync(review: true);
        var looked = await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{second}/review", new { decision = "reject", reason = "No degree", rowVersion = await rig.VersionAsync("applications", second) }, Ct);
        Assert.True(looked.Status == HttpStatusCode.OK, looked.Body);
        Assert.Equal(1, await SentAsync(secondMail));
        var (third, _, thirdMail) = await rig.ApplyAsync();
        var withdrawn = await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{third}/withdraw", new { reason = "Took another job", rowVersion = await rig.VersionAsync("applications", third) }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.Equal(0, await SentAsync(thirdMail));

        // Opened again by mistake and rejected again: told once (R-3577). A candidate whose data was erased is never written to.
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        var reopened = await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{first}/reopen", new { reason = "TEST mistake", rowVersion = await rig.VersionAsync("applications", first) }, Ct);
        Assert.True(reopened.Status == HttpStatusCode.OK, reopened.Body);
        await RejectAsync(first);
        Assert.Equal(1, await SentAsync(firstMail));
        var (erased, erasedCandidate, erasedMail) = await rig.ApplyAsync();
        await _h.ExecAsync("update hrm.candidates set anonymised_at = now() where id = $1", Ct, erasedCandidate);
        await RejectAsync(erased);
        Assert.Equal(0, await SentAsync(erasedMail));

        await SetAsync("hrm.rec.rejection_message", "false");
        var (fourth, _, fourthMail) = await rig.ApplyAsync();
        await RejectAsync(fourth);
        Assert.Equal(0, await SentAsync(fourthMail));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-05")]
    public async Task FR_HRM_REC_05_G15_a_rejection_by_the_rule_of_a_stage_is_told_once_and_not_beside_the_word_of_the_new_stage()
    {
        var rig = await PartBRig.CreateAsync(_h);
        async Task<long> SentAsync(string email, string code) => await _h.ScalarAsync<long>("select count(*) from ntf.outbound_messages where recipient = $1 and event_code = $2", Ct, email, code);
        var pipeline = await _h.PostAsync(rig.Admin, Staff + "/pipelines", new
        {
            companyId = rig.Company, code = Code("rule"), name = new { en = "TEST rule" }, employmentType = "contract", autoRejectEnabled = true,
            stages = new object[]
            {
                new { code = "talk", name = new { en = "Talk" }, requiredActions = new[] { "scorecards_submitted" } },
                new { code = "last", name = new { en = "Last" }, notifyCandidate = true, message = new { en = "TEST you are in the last round" }, autoReject = new { metric = "scorecard_average", op = "lt", value = 2, reasonCode = "below_threshold" } },
            },
        }, Ct);
        Assert.True(pipeline.Status == HttpStatusCode.Created, pipeline.Body);
        await _h.ExecAsync("update hrm.job_postings set employment_type = 'contract' where id = $1", Ct, rig.Posting.Posting);
        async Task<(string Status, string Email)> MoveAsync(decimal rating)
        {
            var (application, _, email) = await rig.ApplyAsync();
            var interview = await rig.InterviewAsync(application);
            await _h.PostAsync(rig.Recruiter, $"{Staff}/interviews/{interview}/complete", new { rowVersion = await rig.VersionAsync("interviews", interview) }, Ct);
            await rig.SubmitCardAsync(rig.First, await rig.CardOfAsync(interview, rig.First), rating, rating);
            await rig.SubmitCardAsync(rig.Second, await rig.CardOfAsync(interview, rig.Second), rating, rating);
            var moved = await _h.PostAsync(rig.Recruiter, $"{Staff}/applications/{application}/move", new { rowVersion = await rig.VersionAsync("applications", application) }, Ct);
            Assert.True(moved.Status == HttpStatusCode.OK, moved.Body);
            return (moved.Json.GetProperty("status").GetString()!, email);
        }

        var low = await MoveAsync(1);
        Assert.Equal("rejected", low.Status);
        Assert.Equal((1L, 0L), (await SentAsync(low.Email, "hrm.candidate.not_selected"), await SentAsync(low.Email, "hrm.candidate.stage_update")));
        var good = await MoveAsync(4);
        Assert.Equal("active", good.Status);
        Assert.Equal((0L, 1L), (await SentAsync(good.Email, "hrm.candidate.not_selected"), await SentAsync(good.Email, "hrm.candidate.stage_update")));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-03")]
    public async Task FR_HRM_REC_03_G15_the_careers_page_carries_the_companys_own_words_and_lists_jobs_under_departments()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using var c = await OwnerAsync(_h);
        await CareersSupport.EnableAsync(c, Ct);
        var word = Code("Grp");
        async Task<string> UnitAsync(string name)
        {
            var posting = await CareersSupport.PostingAsync(c, rig.Company, Ct, "draft", $"{word} {name}");
            var unit = Guid.CreateVersion7();
            await CareersSupport.ExecAsync(c, "insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by) select $1, company_id, $2, jsonb_build_object('en', $3::text, 'ur', $3::text), unit_type_id, now(), created_by, now(), created_by from org.org_units where id = $4", Ct, unit, Code("U"), $"{word} {name}", rig.Place.OrgUnit);
            await CareersSupport.ExecAsync(c, "update hrm.job_postings set org_unit_id = $2, employment_type = 'permanent' where id = $1", Ct, posting.Posting, unit);
            await CareersSupport.ExecAsync(c, "update hrm.job_postings set status = 'published', published_at = now() - interval '1 minute', published_by = created_by where id = $1", Ct, posting.Posting);
            return posting.PublicId;
        }

        string[] made = [await UnitAsync("B"), await UnitAsync("C"), await UnitAsync("A")];
        async Task<JsonElement> ListAsync(string query) => (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/postings?search={word}{query}")).Json;
        var plain = await ListAsync("");
        Assert.Equal(string.Empty, plain.GetProperty("intro").GetString());
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("groupBy").ValueKind);

        await SetAsync("hrm.rec.careers_intro_en", "\"We are a family firm.\\n\\n<b>Join us</b>\"");
        await SetAsync("hrm.rec.careers_group", "\"department\"");
        var grouped = await ListAsync("&pageSize=2");
        Assert.Equal("We are a family firm.\n\n<b>Join us</b>", grouped.GetProperty("intro").GetString()); // plain text: the page shows it as text, never as markup
        Assert.Equal("department", grouped.GetProperty("groupBy").GetString());
        var ids = grouped.GetProperty("items").EnumerateArray().Concat((await ListAsync("&pageSize=2&page=2")).GetProperty("items").EnumerateArray()).Select(i => i.GetProperty("publicId").GetString()).ToList();
        Assert.Equal([made[2], made[0], made[1]], ids); // A, B, C across the pages
        Assert.Equal("Permanent", grouped.GetProperty("items")[0].GetProperty("employmentType").GetString());

        // The Urdu page falls back to the English words until there are Urdu ones.
        Assert.StartsWith("We are", (await ListAsync("&lang=ur")).GetProperty("intro").GetString(), StringComparison.Ordinal);
        await SetAsync("hrm.rec.careers_intro_ur", "\"ہم ایک خاندانی ادارہ ہیں\"");
        Assert.Equal("ہم ایک خاندانی ادارہ ہیں", (await ListAsync("&lang=ur")).GetProperty("intro").GetString());
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-01")]
    public async Task FR_HRM_REC_01_FR_HRM_POS_02_G15_a_person_who_starts_later_takes_the_place_and_an_optional_field_can_be_emptied()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var budget = await _h.ScalarAsync<int>("select count(distinct employment_id)::int from hrm.employment_assignments where org_unit_id = $1", Ct, rig.Place.OrgUnit) + 3; // the rig's own open request seeks one, this one two
        await _h.ExecAsync("""
            insert into hrm.headcount_budgets (id, company_id, org_unit_id, grade_id, sanctioned_count, valid_from, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, null, $4, date '2020-01-01', now(), created_by, now(), created_by, 1 from org.companies where id = $2
            """, Ct, Guid.CreateVersion7(), rig.Company, rig.Place.OrgUnit, budget);
        var draft = await _h.PostAsync(rig.Recruiter, Staff + "/requisitions", new
        {
            companyId = rig.Company, orgUnitId = rig.Place.OrgUnit, jobTitle = "Officer", headcount = 2, employmentType = "permanent", justification = "Growth", neededBy = _h.Today.AddDays(60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var id = draft.Json.GetProperty("id").GetGuid();
        async Task<string> CheckAsync() => (await _h.GetAsync(rig.Recruiter, $"{Staff}/requisitions/{id}/check", Ct)).Json.GetProperty("result").GetString()!;
        Assert.Equal("ok", await CheckAsync());

        // Somebody hired today who starts next month is counted today: before, the same place could be promised twice.
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(rig.Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = rig.Company, employeeType = "permanent", joiningDate = _h.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            assignment = new { orgUnitId = rig.Place.OrgUnit, branchId = rig.Place.Branch, title = "Officer" },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        Assert.Equal("no_vacancy", await CheckAsync());

        var emptied = await _h.PutAsync(rig.Recruiter, $"{Staff}/requisitions/{id}", new { headcount = 1, clear = new[] { "employmentType", "neededBy", "justification" }, rowVersion = draft.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(emptied.Status == HttpStatusCode.OK, emptied.Body);
        Assert.All(new[] { "employmentType", "neededBy", "justification" }, f => Assert.Equal(JsonValueKind.Null, emptied.Json.GetProperty(f).ValueKind));
        Assert.Equal("Officer", emptied.Json.GetProperty("jobTitle").GetString());
        var named = (await _h.GetAsync(rig.Recruiter, $"{Staff}/requisitions/{id}", Ct)).Json.GetProperty("names");
        Assert.True(named.GetProperty("unit").GetProperty("en").GetString()!.Length > 0);
        Assert.Equal(JsonValueKind.Null, named.GetProperty("employmentType").ValueKind);
        Assert.Equal("ok", await CheckAsync());
    }
}
