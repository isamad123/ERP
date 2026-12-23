#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// Performance of recruitment at the size the slice names (S1.66 "Rules and checks": the internal list and board with 50,000 applications; part b's leftover R-942; architecture reference
/// section 12, standard page p95 under 2 seconds): a customer of its own, one real application made by SQL as the careers page makes it and copied 50,000 times with new keys, spread over the
/// three stages of the pipeline, 5,000 of the candidates in a talent pool on a consent in force. Then the board, the application and candidate lists and the review queue of the one posting,
/// the offers list, a pool search by skill and a pool's members, each asked twenty times, and one run of the retention job over all of them (nobody is due, so it only looks).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
[Trait("Requirement", "FR-HRM-REC-05")]
public sealed class RecruitmentScaleTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int Samples = 20;
    private const int Applications = 50_000;
    private const int Members = 5_000;
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForLoadAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S166c_FR_HRM_REC_05_the_board_lists_pool_search_and_retention_answer_at_p95_under_two_seconds_with_50000_applications_for_one_posting()
    {
        var rig = await PartBRig.CreateAsync(_h);
        var load = Stopwatch.StartNew();
        var data = await RecruitmentScaleData.CloneAsync(_h, rig, Applications, Members);
        var timings = new List<string> { $"applications {Applications + 1}", $"pool members {Members}", $"load {load.Elapsed.TotalSeconds:0.0}s" };
        var pool = data.Pool;
        var recruiter = rig.Recruiter;
        var R = Staff;
        foreach (var (name, call) in RecruitmentScaleData.Calls(_h, rig, pool))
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

        var pooled = await _h.GetAsync(recruiter, $"{R}/talent-pools/{pool}/members?pageSize=50", Ct);
        Assert.Equal(Members, pooled.Json.GetProperty("total").GetInt32()); // every member is in force and in the recruiter's scope

        // One run of the retention job over every candidate: nobody is due (their posting is open), so it only looks; the run is a job step, so it is timed once and not held to the page limit.
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync("hrm.rec_retention", ct: Ct);
        var started = Stopwatch.StartNew();
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        started.Stop();
        Assert.Equal("succeeded", await jobs.StatusAsync(run, Ct));
        timings.Add($"retention job over {Applications + 1} candidates: {started.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s ({string.Join(" | ", await jobs.LogsAsync(run, Ct))})");
        TestContext.Current.SendDiagnosticMessage("S1.66d scale: " + string.Join("; ", timings));
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "s166c-scale.txt"), string.Join("\n", timings), Ct);
    }

    private static void Record(List<string> timings, string name, List<long> times)
    {
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        timings.Add($"{name}: median {times[times.Count / 2]} ms, p95 {p95} ms");
        Assert.True(p95 < 2000, $"{name} took {p95} ms at p95; {string.Join("; ", timings)}");
    }
}

/// <summary>
/// The recruitment data and requests of the scale measure, shared with the Release 1.1 load test (slice S1.76c): one real application copied with new keys over the three stages of the pipeline, some
/// of the candidates in a talent pool on a consent in force; then the calls a recruiter's screens make over them.
/// </summary>
internal static class RecruitmentScaleData
{
    public static async Task<(string Tag, Guid Pool)> CloneAsync(AccessHarness h, PartBRig rig, int applications, int members)
    {
        ArgumentNullException.ThrowIfNull(h);
        ArgumentNullException.ThrowIfNull(rig);
        var (application, candidate, _) = await rig.ApplyAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var c = await h.OwnerAsync(ct: Ct);
        await CareersSupport.ExecAsync(c, "update hrm.candidates set city = 'Lahore', profile = '{\"skills\":[\"Excel\"],\"experience\":[\"Auditor\"]}'::jsonb where id = $1", Ct, candidate);
        var by = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;

        foreach (var sql in new[]
        {
            $"""
            insert into hrm.candidates
            select r.* from hrm.candidates t, generate_series(1, {applications}) g,
                 lateral jsonb_populate_record(null::hrm.candidates, to_jsonb(t) || jsonb_build_object('id', md5('{tag}c' || g)::uuid, 'email', 'perf-{tag}-' || g || '@example.test',
                    'email_hash', '\x' || md5('{tag}h' || g), 'phone_hash', null, 'last_name', 'Candidate' || g)) r
            where t.id = '{candidate}'
            """,
            $"""
            insert into hrm.applications
            select r.* from hrm.applications t, generate_series(1, {applications}) g,
                 lateral jsonb_populate_record(null::hrm.applications, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'candidate_id', md5('{tag}c' || g)::uuid,
                    'review_needed', g % 10 = 0, 'stage_id', case g % 3 when 0 then '{rig.Screening}' when 1 then '{rig.Interview}' else '{rig.Decision}' end)) r
            where t.id = '{application}'
            """,
            $"""
            insert into hrm.talent_pools (id, company_id, code, name_i18n, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
            values ('{Guid.CreateVersion7()}', '{rig.Company}', 'perf{tag}', jsonb_build_object('en', 'Perf pool'), true, false, now(), '{by}', now(), '{by}', 1)
            """,
            $"""
            insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by)
            select md5('{tag}k' || g)::uuid, md5('{tag}c' || g)::uuid, 'talent_pool', 'given', 'v1', now(), now() + interval '300 days', 'careers_page', now(), '{by}' from generate_series(1, {members}) g
            """,
            $"""
            insert into hrm.talent_pool_members (id, pool_id, candidate_id, consent_id, added_by, created_at, created_by, updated_at, updated_by, row_version)
            select md5('{tag}m' || g)::uuid, (select id from hrm.talent_pools where code = 'perf{tag}'), md5('{tag}c' || g)::uuid, md5('{tag}k' || g)::uuid, '{by}', now(), '{by}', now(), '{by}', 1 from generate_series(1, {members}) g
            """,
        })
        {
            await CareersSupport.ExecAsync(c, sql, Ct);
        }

        Assert.Equal(applications + 1L, await AccessHarness.ScalarAsync<long>(c, "select count(*) from hrm.applications where posting_id = $1", Ct, rig.Posting.Posting));
        await CareersSupport.ExecAsync(c, "analyze hrm.candidates; analyze hrm.applications; analyze hrm.candidate_consents; analyze hrm.talent_pool_members", Ct);
        return (tag, await AccessHarness.ScalarAsync<Guid>(c, "select id from hrm.talent_pools where code = $1", Ct, "perf" + tag));
    }

    public static (string Name, Func<Task<HttpStatusCode>> Call)[] Calls(AccessHarness h, PartBRig rig, Guid pool)
    {
        var recruiter = rig.Recruiter;
        var R = Staff;
        return new (string Name, Func<Task<HttpStatusCode>> Call)[]
        {
            ("board (first page of every stage)", async () => (await h.GetAsync(recruiter, $"{R}/postings/{rig.Posting.Posting}/board?pageSize=50", Ct)).Status),
            ("recruiter applications", async () => (await h.GetAsync(recruiter, $"{R}/applications?postingId={rig.Posting.Posting}&pageSize=50", Ct)).Status),
            ("recruiter review queue", async () => (await h.GetAsync(recruiter, $"{R}/applications?postingId={rig.Posting.Posting}&reviewNeeded=true&pageSize=50", Ct)).Status),
            ("recruiter candidates (search)", async () => (await h.GetAsync(recruiter, $"{R}/candidates?companyId={rig.Company}&search=Candidate4999&pageSize=50", Ct)).Status),
            ("offers", async () => (await h.GetAsync(recruiter, $"{R}/offers?pageSize=50", Ct)).Status),
            ("pool members", async () => (await h.GetAsync(recruiter, $"{R}/talent-pools/{pool}/members?pageSize=50", Ct)).Status),
            ("pool search by skill", async () => (await h.GetAsync(recruiter, $"{R}/talent-search?skill=excel&pageSize=50", Ct)).Status),
            // Part d (S1.66d): the recruitment reports read views over every application of the customer, and are asked for the customer's whole company.
            ("report: time to fill", async () => (await h.GetAsync(recruiter, $"{R}/reports/time_to_fill?companyId={rig.Company}", Ct)).Status),
            ("report: source effectiveness", async () => (await h.GetAsync(recruiter, $"{R}/reports/sources?companyId={rig.Company}", Ct)).Status),
            ("report: offer acceptance", async () => (await h.GetAsync(recruiter, $"{R}/reports/offer_acceptance?companyId={rig.Company}", Ct)).Status),
            ("report: pipeline conversion", async () => (await h.GetAsync(recruiter, $"{R}/reports/pipeline_conversion?companyId={rig.Company}", Ct)).Status),
            ("report: time in stage", async () => (await h.GetAsync(recruiter, $"{R}/reports/time_in_stage?companyId={rig.Company}", Ct)).Status),
            ("report: cost per hire", async () => (await h.GetAsync(recruiter, $"{R}/reports/cost_per_hire?companyId={rig.Company}", Ct)).Status),
        };
    }
}
