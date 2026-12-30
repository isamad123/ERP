using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Recruitment;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.UnitTests.Recruitment;

/// <summary>
/// Pure rules of recruitment part a (slice S1.66a; FR-HRM-REC-01 to -03, BR-12): the HTML sanitiser against stored script, the vacancy decision, questions, answers and
/// knockouts (never a rejection), e-mail normalising, the token formats and the resume file kinds.
/// </summary>
[Trait("Requirement", "FR-HRM-REC-02")]
public sealed class RecruitmentUnitTests
{
    private static readonly string[] ChoiceA = ["a"];
    private static readonly string[] ChoiceB = ["b"];

    [Theory]
    [InlineData("<script>alert(1)</script><p>Hi</p>", "<p>Hi</p>")]
    [InlineData("<p onclick=\"x()\" style=\"color:red\">Text</p>", "<p>Text</p>")]
    [InlineData("<img src=x onerror=alert(1)>Text", "Text")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>", "<a>x</a>")]
    [InlineData("<a href=\"JaVaScRiPt:alert(1)\">x</a>", "<a>x</a>")]
    [InlineData("<a href=\"java&#x09;script:alert(1)\">x</a>", "<a>x</a>")]
    [InlineData("<a href=\"https://example.com/job?a=1&amp;b=2\" target=\"_blank\">x</a>", "<a href=\"https://example.com/job?a=1&amp;b=2\" rel=\"nofollow noopener noreferrer\">x</a>")]
    [InlineData("<svg><script>alert(1)</script></svg>Ok", "Ok")]
    [InlineData("<style>body{}</style><b>B</b>", "<b>B</b>")]
    [InlineData("<p>unclosed <strong>bold", "<p>unclosed <strong>bold</strong></p>")]
    [InlineData("<!-- <script>x</script> -->text", "text")]
    [InlineData("&lt;script&gt;alert(1)&lt;/script&gt;", "&lt;script&gt;alert(1)&lt;/script&gt;")]
    [InlineData("<scr<script>ipt>alert(1)</script>", "&lt;scr")]
    [InlineData("a < b and c > d", "a &lt; b and c &gt; d")]
    [InlineData("<iframe src=\"https://evil\"></iframe><ul><li>one</li></ul>", "<ul><li>one</li></ul>")]
    [InlineData("<P><EM>Up</EM></P>", "<p><em>Up</em></p>")]
    public void FR_HRM_REC_02_the_sanitiser_keeps_only_the_allowed_tags_and_safe_links(string input, string expected)
    {
        Assert.Equal(expected, RichText.Sanitize(input));
    }

    [Fact]
    public void FR_HRM_REC_02_sanitising_twice_changes_nothing_and_no_output_carries_a_script_or_handler()
    {
        string[] samples = ["<p>x<script>y</script></p>", "<a href='https://a.b/c'>l</a>", "<<a>>", "<a href=\"mailto:jobs@example.com\">mail</a>", "<p>Urdu: ملازمت</p>"];
        foreach (var sample in samples)
        {
            var once = RichText.Sanitize(sample);
            Assert.Equal(once, RichText.Sanitize(once));
            Assert.DoesNotContain("<script", once, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("javascript:", once, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" on", once.Replace(" rel=", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("Urdu: ملازمت", RichText.PlainText("<p>Urdu: ملازمت</p>"));
    }

    [Theory]
    [InlineData(" Ali@Example.COM ", "ali@example.com")]
    [InlineData("a@b", null)]
    [InlineData("a@@b.com", null)]
    [InlineData("a b@c.com", null)]
    [InlineData("a@b..com", null)]
    [InlineData("<a@b.com>", null)]
    [InlineData("", null)]
    public void FR_HRM_REC_03_email_addresses_are_normalised_or_refused(string input, string? expected)
    {
        Assert.Equal(expected, RecruitmentRules.NormalizeEmail(input));
    }

    [Theory]
    [InlineData(2.0, 1.0, 0.0, 1, BudgetDecision.Ok)]
    [InlineData(2.0, 1.0, 1.0, 1, BudgetDecision.NoVacancy)]
    [InlineData(3.0, 0.5, 0.0, 2, BudgetDecision.Ok)]
    [InlineData(1.0, 1.0, 0.0, 1, BudgetDecision.NoVacancy)]
    public void FR_HRM_REC_01_the_vacancy_check_counts_holders_and_other_requests(double budget, double filled, double reserved, int asked, string result)
    {
        Assert.Equal(result, RecruitmentRules.Decide((decimal)budget, (decimal)filled, (decimal)reserved, asked).Result);
    }

    [Fact]
    public void FR_HRM_REC_01_no_budget_row_is_no_budget()
    {
        var d = RecruitmentRules.Decide(null, 0, 0, 1);
        Assert.Equal(BudgetDecision.NoBudget, d.Result);
        Assert.False(d.Passed);
    }

    [Fact]
    public void FR_HRM_REC_02_question_checks_refuse_bad_kinds_texts_choices_and_knockouts()
    {
        var text = JsonSerializer.SerializeToElement(new { en = "Years of experience?", ur = "تجربہ؟" });
        Assert.Empty(RecruitmentRules.CheckQuestion("number", text, [], JsonSerializer.SerializeToElement(new { op = "lt", value = 2 })));
        Assert.Contains("kind", RecruitmentRules.CheckQuestion("essay", text, [], null));
        Assert.Contains("text", RecruitmentRules.CheckQuestion("text", JsonSerializer.SerializeToElement(new { ur = "only urdu" }), [], null));
        Assert.Contains("options", RecruitmentRules.CheckQuestion("choice", text, [], null));
        Assert.Contains("knockout", RecruitmentRules.CheckQuestion("text", text, [], JsonSerializer.SerializeToElement(new { op = "eq", value = "x" })));
        Assert.Contains("knockout", RecruitmentRules.CheckQuestion("choice", text, ["a", "b"], JsonSerializer.SerializeToElement(new { op = "eq", value = "c" })));
        Assert.Empty(RecruitmentRules.CheckQuestion("choice", text, ["a", "b"], JsonSerializer.SerializeToElement(new { op = "in", value = ChoiceA })));
    }

    [Fact]
    public void FR_HRM_REC_05_a_knockout_only_marks_the_application_for_review_with_its_reason()
    {
        var q1 = new QuestionRule(Guid.NewGuid(), "number", true, [], JsonSerializer.SerializeToElement(new { op = "lt", value = 2 }));
        var q2 = new QuestionRule(Guid.NewGuid(), "yes_no", true, [], JsonSerializer.SerializeToElement(new { op = "eq", value = false }));
        var q3 = new QuestionRule(Guid.NewGuid(), "choice", false, ["a", "b"], JsonSerializer.SerializeToElement(new { op = "in", value = ChoiceB }));
        var answers = new Dictionary<Guid, JsonElement>
        {
            [q1.Id] = JsonSerializer.SerializeToElement(1m),
            [q2.Id] = JsonSerializer.SerializeToElement(true),
            [q3.Id] = JsonSerializer.SerializeToElement("b"),
        };
        var hits = RecruitmentRules.Knockouts([q1, q2, q3], answers);
        Assert.Equal([q1.Id, q3.Id], hits.Select(h => h.QuestionId));
        Assert.Equal("knockout.lt", hits[0].Reason);
    }

    [Fact]
    public void FR_HRM_REC_03_answers_are_checked_by_kind_and_required()
    {
        var number = new QuestionRule(Guid.NewGuid(), "number", true, [], null);
        Assert.Equal("required", RecruitmentRules.Answer(number, null).Error);
        Assert.Equal(3.5m, RecruitmentRules.Answer(number, JsonSerializer.SerializeToElement("3.5")).Value!.Value.GetDecimal());
        Assert.Equal("invalid", RecruitmentRules.Answer(number, JsonSerializer.SerializeToElement("x")).Error);
        foreach (var typed in "1,5 1,250,000 12,50,000".Split(' '))
        {
            Assert.Equal("invalid", RecruitmentRules.Answer(number, JsonSerializer.SerializeToElement(typed)).Error);
        }
        var choice = new QuestionRule(Guid.NewGuid(), "choice", false, ["a"], null);
        Assert.Null(RecruitmentRules.Answer(choice, null).Error);
        Assert.Equal("invalid", RecruitmentRules.Answer(choice, JsonSerializer.SerializeToElement("z")).Error);
        var text = new QuestionRule(Guid.NewGuid(), "text", true, [], null);
        Assert.Equal("too_long", RecruitmentRules.Answer(text, JsonSerializer.SerializeToElement(new string('x', 2001))).Error);
    }

    [Fact]
    public void FR_HRM_REC_03_form_tokens_must_be_neither_too_young_nor_too_old_and_tokens_parse_strictly()
    {
        var now = DateTimeOffset.Parse("2026-12-13T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(RecruitmentRules.FormTokenFresh(now.AddSeconds(-1), now));
        Assert.True(RecruitmentRules.FormTokenFresh(now.AddSeconds(-10), now));
        Assert.False(RecruitmentRules.FormTokenFresh(now.AddHours(-3), now));
        Assert.Equal((123L, "mac"), RecruitmentRules.ReadFormToken("123.mac"));
        Assert.Null(RecruitmentRules.ReadFormToken("x.mac"));
        Assert.Null(RecruitmentRules.ReadFormToken("-5.mac"));
        var id = Guid.NewGuid();
        var token = RecruitmentRules.SessionToken(id, 3, 99, "m");
        Assert.Equal((id, 3, 99L, "m"), RecruitmentRules.ReadSessionToken(token));
        Assert.Null(RecruitmentRules.ReadSessionToken(token + ".x"));
        Assert.True(RecruitmentRules.IsPublicId("0123456789abcdef0123456789abcdef"));
        Assert.False(RecruitmentRules.IsPublicId("0123456789ABCDEF0123456789abcdef"));
        Assert.False(RecruitmentRules.IsPublicId("../../etc/passwd"));
    }

    [Fact]
    public void FR_HRM_REC_03_a_posting_takes_applications_only_when_published_public_and_within_its_dates()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(RecruitmentRules.Accepting("published", false, null, null, null, now));
        Assert.False(RecruitmentRules.Accepting("published", true, null, null, null, now));
        Assert.False(RecruitmentRules.Accepting("draft", false, null, null, null, now));
        Assert.False(RecruitmentRules.Accepting("published", false, null, now.AddDays(1), null, now));
        Assert.False(RecruitmentRules.Accepting("published", false, null, null, now, now));
    }

    [Fact]
    public void FR_HRM_REC_03_resumes_are_pdf_doc_or_docx_by_name_and_content()
    {
        Assert.True(ResumeFiles.Acceptable("cv.pdf", "%PDF-1.7 ..."u8.ToArray()));
        Assert.False(ResumeFiles.Acceptable("cv.pdf", "<html><script>"u8.ToArray()));
        Assert.False(ResumeFiles.Acceptable("cv.html", "%PDF-1.7"u8.ToArray()));
        Assert.True(ResumeFiles.Acceptable("cv.docx", [0x50, 0x4B, 0x03, 0x04, 0]));
        Assert.True(ResumeFiles.Acceptable("cv.DOC", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0]));
        Assert.Equal("cv.pdf", ResumeFiles.SafeName("C:\\Users\\x\\cv.pdf"));
        Assert.Equal("evil.pdf", ResumeFiles.SafeName("../../evil.pdf"));
        Assert.Equal("resume.pdf", ResumeFiles.SafeName(".pdf"));
    }

    [Fact]
    public void FR_HRM_REC_03_a_public_request_acts_as_the_provisioned_system_user()
    {
        Assert.Equal(BaselineSeed.SystemUserId, PublicRequestActor.SystemUserId);
    }

    [Fact]
    public void FR_HRM_ROL_01_FR_HRM_REC_01_the_recruitment_permissions_are_in_the_manifest_and_every_text_and_error_key_exists_in_english_and_urdu()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Erp.sln")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var declared = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.All(Erp.Hrm.Contracts.Recruitment.RecruitmentPermissions.HandWritten, c => Assert.Contains(c, declared));
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Recruitment/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "recruitment.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "recruitment.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(ur.Values, v => Assert.Matches(@"\p{IsArabic}", v));
        Assert.All(Erp.Hrm.Contracts.Recruitment.RecruitmentPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));

        // Every recruitment or careers error key the services answer with has a text.
        var sources = Directory.GetFiles(Path.Combine(root, "src/Modules/Hrm"), "*.cs", SearchOption.AllDirectories).Where(f => f.Contains("Recruitment", StringComparison.Ordinal) && !f.Contains("/Generated/", StringComparison.Ordinal));
        var used = sources.SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"(errors\\.hrm\\.(?:recruitment|careers)\\.[a-z_.]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(used);
        Assert.All(used, k => Assert.True(en.ContainsKey(k), k));
    }

    /// <summary>G15 (R-3530): a job for own people first is for the careers page from its public day on, the moment itself included.</summary>
    [Theory]
    [InlineData(false, null, true, "public")]
    [InlineData(true, null, false, "internal")]
    [InlineData(true, 1, false, "internal_first")]
    [InlineData(true, 0, true, "internal_first")]
    [InlineData(true, -1, true, "internal_first")]
    [Trait("Requirement", "FR-HRM-REC-15")]
    public void FR_HRM_REC_15_G15_for_whom_a_job_is(bool internalOnly, int? publicInHours, bool isPublic, string audience)
    {
        var now = new DateTimeOffset(2027, 1, 10, 19, 0, 0, TimeSpan.Zero);
        var from = publicInHours is { } h ? now.AddHours(h) : (DateTimeOffset?)null;
        Assert.Equal(isPublic, PostingAudience.IsPublic(internalOnly, from, now));
        Assert.Equal(isPublic, RecruitmentRules.Accepting("published", internalOnly, from, null, null, now));
        Assert.Equal(audience, PostingAudience.Of(internalOnly, from));
    }

    /// <summary>G15 (R-3532): the day somebody types is the company's day, begins and ends there, and comes back as the same day; also where the clocks change at midnight.</summary>
    [Theory]
    [InlineData("Asia/Karachi", "2027-01-10", "2027-01-10T18:59:59Z")]
    [InlineData("America/New_York", "2027-03-14", "2027-03-15T03:59:59Z")]
    [InlineData("Asia/Beirut", "2027-03-27", "2027-03-27T21:59:59Z")]
    [InlineData("Asia/Beirut", "2027-03-28", "2027-03-28T20:59:59Z")]
    [InlineData("UTC", "2027-12-31", "2027-12-31T23:59:59Z")]
    [Trait("Requirement", "FR-HRM-REC-02")]
    public void FR_HRM_REC_02_G15_a_day_is_the_companys_own_day(string zoneId, string day, string lastSecond)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var d = DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(DateTimeOffset.Parse(lastSecond, System.Globalization.CultureInfo.InvariantCulture), RecruitmentDays.End(d, zone));
        Assert.Equal(d, RecruitmentDays.Of(RecruitmentDays.End(d, zone), zone));
        Assert.Equal(d, RecruitmentDays.Of(RecruitmentDays.Start(d, zone), zone));
        Assert.Equal(d.AddDays(-1), RecruitmentDays.Of(RecruitmentDays.Start(d, zone).AddSeconds(-1), zone));
    }
}
