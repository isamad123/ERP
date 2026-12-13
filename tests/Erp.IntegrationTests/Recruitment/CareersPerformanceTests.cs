#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Performance of the public careers page and the recruiter's lists (slice S1.66a, "Rules and checks": public posting list and apply with 5,000 applications for one posting; architecture
/// reference section 12, standard page p95 under 2 seconds): a customer of its own, one real application made through the API and copied 5,000 times with new keys (candidates, applications,
/// answers), then the public list, the posting, the form and the apply call, and the recruiter's application and candidate lists asked twenty times each (ten applies, each with its own e-mail
/// and code). The internal list and board at 50,000 applications belong to part b (the board), R-707.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
[Trait("Requirement", "FR-HRM-REC-03")]
public sealed class CareersPerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int Samples = 20;
    private const int Applications = 5_000;
    private const string B = CareersSupport.Base;
    private AccessHarness _h = null!;
    private Guid _company;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Host => TenancyFixture.HostOf(_h.Code);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForLoadAsync(fx);
        _h.Clock.Reset();
        await using var c = await _h.OwnerAsync(ct: Ct);
        await CareersSupport.EnableAsync(c, Ct);
        _company = await _h.CompanyAsync(Ct);
        var (unit, _) = await Employments.EmploymentTestSupport.PlaceAsync(_h, _company, Ct);
        await _h.ExecAsync("update org.org_units set is_active = true where id = $1", Ct, unit);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<CareersReply> Send(HttpMethod method, string path, object? json = null, HttpContent? content = null) =>
        CareersSupport.SendAsync(_h.App, Host, method, path, json, content, "198.51.100.77", ct: Ct);

    private async Task<HttpContent> ApplicationAsync(CareersPosting p, string email)
    {
        var form = await Send(HttpMethod.Get, $"{B}/postings/{p.PublicId}/form");
        Assert.True(form.Status == HttpStatusCode.OK, form.Body);
        var token = form.Json.GetProperty("formToken").GetString()!;
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        var asked = await Send(HttpMethod.Post, $"{B}/codes", new { email, purpose = "apply", @for = p.PublicId, formToken = token });
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using var c = await _h.OwnerAsync(ct: Ct);
        var code = await CareersSupport.CodeAsync(fx, c, _h.Code, email, Ct);
        return CareersSupport.Form(new
        {
            firstName = "Perf", lastName = "Candidate", email, profile = new { education = new[] { "BCom" }, experience = Array.Empty<string>(), skills = new[] { "Excel" } },
            answers = new Dictionary<string, object> { [p.Question.ToString()] = true }, consentProcess = true, consentPool = false, noticeVersion = CareersSupport.NoticeVersion, code, formToken = token,
        }, ("resume", "cv.pdf", CareersSupport.Pdf()));
    }

    private static string Email(string tag, int i) => $"perf-{tag}-{i}@example.test";

    [Fact]
    public async Task S166a_FR_HRM_REC_03_the_careers_page_apply_and_the_recruiter_lists_answer_at_p95_under_two_seconds_with_5000_applications_for_one_posting()
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        var p = await CareersSupport.PostingAsync(c, _company, Ct, title: "Performance clerk");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var seed = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: await ApplicationAsync(p, Email(tag, 0)));
        Assert.True(seed.Status == HttpStatusCode.Accepted, seed.Body);
        var candidate = await AccessHarness.ScalarAsync<Guid>(c, "select candidate_id from hrm.applications where posting_id = $1", Ct, p.Posting);
        var application = await AccessHarness.ScalarAsync<Guid>(c, "select id from hrm.applications where posting_id = $1", Ct, p.Posting);

        var load = Stopwatch.StartNew();
        foreach (var sql in new[]
        {
            $"""
            insert into hrm.candidates
            select r.* from hrm.candidates t, generate_series(1, {Applications}) g,
                 lateral jsonb_populate_record(null::hrm.candidates, to_jsonb(t) || jsonb_build_object('id', md5('{tag}c' || g)::uuid, 'email', 'perf-{tag}-' || g || '@example.test',
                    'email_hash', '\x' || md5('{tag}h' || g), 'phone_hash', null, 'last_name', 'Candidate' || g)) r
            where t.id = '{candidate}'
            """,
            $"""
            insert into hrm.applications
            select r.* from hrm.applications t, generate_series(1, {Applications}) g,
                 lateral jsonb_populate_record(null::hrm.applications, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'candidate_id', md5('{tag}c' || g)::uuid,
                    'review_needed', g % 10 = 0)) r
            where t.id = '{application}'
            """,
            $"""
            insert into hrm.application_answers
            select r.* from hrm.application_answers t, generate_series(1, {Applications}) g,
                 lateral jsonb_populate_record(null::hrm.application_answers, to_jsonb(t) || jsonb_build_object('id', md5('{tag}q' || g)::uuid, 'application_id', md5('{tag}a' || g)::uuid,
                    'candidate_id', md5('{tag}c' || g)::uuid)) r
            where t.application_id = '{application}'
            """,
        })
        {
            await CareersSupport.ExecAsync(c, sql, Ct);
        }

        Assert.Equal(Applications + 1L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, p.Posting));
        await CareersSupport.ExecAsync(c, "analyze hrm.candidates; analyze hrm.applications; analyze hrm.application_answers", Ct);
        var timings = new List<string> { $"applications {Applications + 1}", $"load {load.Elapsed.TotalSeconds:0.0}s" };

        var recruiter = await _h.UserAsync(Ct, null, "recruiter");
        var all = await _h.GetAsync(recruiter, $"/api/hrm/recruitment/applications?postingId={p.Posting}&pageSize=50", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.Equal(Applications + 1L, all.Json.GetProperty("total").GetInt64()); // the recruiter sees every copy: the lists below measure the full posting
        var calls = new (string Name, Func<Task<HttpStatusCode>> Call)[]
        {
            ("public list", async () => (await Send(HttpMethod.Get, $"{B}/postings")).Status),
            ("public list (search)", async () => (await Send(HttpMethod.Get, $"{B}/postings?search=Performance")).Status),
            ("public posting", async () => (await Send(HttpMethod.Get, $"{B}/postings/{p.PublicId}")).Status),
            ("public form", async () => (await Send(HttpMethod.Get, $"{B}/postings/{p.PublicId}/form")).Status),
            ("recruiter applications", async () => (await _h.GetAsync(recruiter, $"/api/hrm/recruitment/applications?postingId={p.Posting}&pageSize=50", Ct)).Status),
            ("recruiter review queue", async () => (await _h.GetAsync(recruiter, $"/api/hrm/recruitment/applications?postingId={p.Posting}&reviewNeeded=true&pageSize=50", Ct)).Status),
            ("recruiter candidates (search)", async () => (await _h.GetAsync(recruiter, $"/api/hrm/recruitment/candidates?companyId={_company}&search=Candidate4999&pageSize=50", Ct)).Status),
            ("recruiter postings", async () => (await _h.GetAsync(recruiter, $"/api/hrm/recruitment/postings?companyId={_company}", Ct)).Status),
        };

        foreach (var (name, call) in calls)
        {
            Assert.Equal(HttpStatusCode.OK, await call()); // the first call of a query shape compiles it
            var times = new List<long>();
            for (var i = 0; i < Samples; i++)
            {
                var watch = Stopwatch.StartNew();
                var status = await call();
                watch.Stop();
                Assert.Equal(HttpStatusCode.OK, status);
                times.Add(watch.ElapsedMilliseconds);
            }

            Record(timings, name, times);
        }

        // Applying: the stored application, its files and the confirmation in one call, each with its own e-mail and code (prepared outside the measured call).
        var applies = new List<long>();
        for (var i = 1; i <= 10; i++)
        {
            var content = await ApplicationAsync(p, Email(tag, 100_000 + i));
            var watch = Stopwatch.StartNew();
            var applied = await Send(HttpMethod.Post, $"{B}/postings/{p.PublicId}/applications", content: content);
            watch.Stop();
            Assert.True(applied.Status == HttpStatusCode.Accepted, applied.Body);
            applies.Add(watch.ElapsedMilliseconds);
        }

        Record(timings, "apply", applies);
        TestContext.Current.SendDiagnosticMessage("S1.66a careers: " + string.Join("; ", timings));
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "s166a-careers.txt"), string.Join("\n", timings), Ct);
    }

    private static void Record(List<string> timings, string name, List<long> times)
    {
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        timings.Add($"{name}: median {times[times.Count / 2]} ms, p95 {p95} ms");
        Assert.True(p95 < 2000, $"{name} took {p95} ms at p95; {string.Join("; ", timings)}");
    }
}
