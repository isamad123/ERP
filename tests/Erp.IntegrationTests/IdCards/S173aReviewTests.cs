#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;

namespace Erp.IntegrationTests.IdCards;

/// <summary>
/// The fixes of the post-merge review of S1.73a instalment 2 (`docs/reviews/S1.73-review.md`) that concern the end of an employment, through the real API, the real separation job
/// and a real PostgreSQL: an ID card ends with its employment and the public check asks for a current employment (H1, FR-HRM-EMP-14); the end of a concurrent employment leaves
/// the user of the person's other job enabled (H2, FR-HRM-EMP-13); a card is printed only with an https verify address (L10).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class S173aReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Check = "/api/public/id-cards/";
    private const string Separations = "/api/hrm/separations";
    private const string Employments = "/api/hrm/employments";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
        await TenantSettingAsync("hrm.idcard.verify_base_url", "https://hr.example.test");
        await TenantSettingAsync("hrm.idcard.verify_rate_per_minute", 1000);
        await TenantSettingAsync("hrm.idcard.verify_customer_rate_per_minute", 10_000);
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task TenantSettingAsync(string key, object value)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "tenant", value, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    /// <summary>A company setting; one that asks for a second administrator is approved by one.</summary>
    private async Task CompanySettingAsync(string key, Guid company, object value)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        Assert.True(held.Status is HttpStatusCode.Accepted or HttpStatusCode.OK, held.Body);
        if (held.Status == HttpStatusCode.Accepted)
        {
            var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }
    }

    /// <summary>Issues a card as an HR administrator of the whole customer (who reads the card template).</summary>
    private async Task<Guid> IssueAsync(Guid employment)
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var made = await _h.PostAsync(hr, $"{Employments}/{employment}/id-cards", new { language = "en" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<string> AnswerAsync(Guid card)
    {
        var reference = await _h.ScalarAsync<string>("select verify_code from hrm.id_cards where id = $1", Ct, card);
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Check + reference, UriKind.Relative));
        request.Headers.Add("X-Test-Remote-Address", "203.0.113." + Random.Shared.Next(10, 250));
        using var response = await client.SendAsync(request, Ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("status").GetString()!;
    }

    /// <summary>HR records the end of the employment with this last working day; accepted at once (the company's recorded exits need no approval).</summary>
    private async Task<Guid> RecordExitAsync(Guid hr, Guid employment, DateOnly lastDay)
    {
        var made = await _h.PostAsync(hr, Separations, new { employmentId = employment, kind = "end_of_contract", lastWorkingDay = Iso(lastDay), note = "Recorded by HR" }, Ct);
        Assert.True(made.Status is HttpStatusCode.Created or HttpStatusCode.Accepted, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal("accepted", await _h.ScalarAsync<string>("select status from hrm.separations where id = $1", Ct, id));
        return id;
    }

    private static async Task RunSeparationJobAsync(JobRig rig, JobWorker worker)
    {
        await rig.QueueAsync("hrm.separation_complete", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
    }

    [Fact]
    public async Task S173a_H1_FR_HRM_EMP_14_the_card_is_revoked_when_the_separation_takes_effect_through_the_nightly_job_and_the_check_answers_revoked()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await CompanySettingAsync("hrm.sep.recorded_exit_needs_approval", o.Company, false);
        var (employment, _) = await o.HireAsync("employee");
        var card = await IssueAsync(employment);
        Assert.Equal("valid", await AnswerAsync(card));
        var separation = await RecordExitAsync(o.Hr, employment, Today.AddDays(1));

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();

        // On notice, before the last working day is over: the card still answers valid.
        await RunSeparationJobAsync(rig, worker);
        Assert.Equal("valid", await AnswerAsync(card));

        // The day after the last working day the job separates the employment: in the same transaction the card is revoked with a system reason and the event is raised.
        _h.Clock.Advance(TimeSpan.FromDays(2));
        await RunSeparationJobAsync(rig, worker);
        Assert.Equal("completed", await _h.ScalarAsync<string>("select status from hrm.separations where id = $1", Ct, separation));
        Assert.Equal("separated", await _h.ScalarAsync<string>("select status from hrm.employments where id = $1", Ct, employment));
        Assert.Equal("revoked", await _h.ScalarAsync<string>("select status from hrm.id_cards where id = $1", Ct, card));
        Assert.Equal("system:employment_ended", await _h.ScalarAsync<string>("select end_reason from hrm.id_cards where id = $1", Ct, card));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.id_card.ended' and aggregate_id = $1", Ct, card));
        Assert.Equal("revoked", await AnswerAsync(card));
    }

    [Fact]
    public async Task S173a_H1_FR_HRM_EMP_14_a_card_whose_row_was_never_ended_answers_revoked_once_its_employment_is_no_longer_current()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (onNotice, _) = await o.HireAsync("employee");
        var (separated, _) = await o.HireAsync("employee");
        var noticeCard = await IssueAsync(onNotice);
        var separatedCard = await IssueAsync(separated);

        // Written by SQL as a card issued before the fix would be left: the employment ended, the card row still says issued.
        await _h.ExecAsync("update hrm.employments set status = 'on_notice', separation_date = $1 where id = $2", Ct, Today.AddDays(-1), onNotice);
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, Today.AddDays(-30), separated);
        Assert.Equal("issued", await _h.ScalarAsync<string>("select status from hrm.id_cards where id = $1", Ct, separatedCard));
        Assert.Equal("revoked", await AnswerAsync(separatedCard));
        Assert.Equal("revoked", await AnswerAsync(noticeCard)); // past its separation date, before the nightly job ran
    }

    [Fact]
    public async Task S173a_L10_FR_HRM_EMP_14_no_card_is_printed_until_the_verify_address_is_an_https_address()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, _) = await o.HireAsync("employee");
        try
        {
            foreach (var address in new[] { "", "http://hr.example.test", "ftp://hr.example.test" })
            {
                await TenantSettingAsync("hrm.idcard.verify_base_url", address);
                var refused = await _h.PostAsync(await _h.UserAsync(Ct, null, "hr_admin"), $"{Employments}/{employment}/id-cards", new { language = "en" }, Ct);
                Assert.Equal(HttpStatusCode.Conflict, refused.Status);
                Assert.Equal("errors.hrm.id_card.no_verify_address", refused.Text("title"));
            }

            Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.id_cards where employment_id = $1", Ct, employment));
            Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from doc.files where owner_type = 'hrm.id_cards' and owner_id not in (select id from hrm.id_cards)", Ct)); // no orphan PDF (L6)
        }
        finally
        {
            await TenantSettingAsync("hrm.idcard.verify_base_url", "https://hr.example.test");
        }

        await IssueAsync(employment);
    }

    [Fact]
    public async Task S173a_H2_FR_HRM_EMP_13_the_end_of_a_concurrent_employment_leaves_the_user_of_the_main_one_enabled_and_the_end_of_the_last_one_disables_it()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var main = await _h.CompanyAsync(Ct);
        var second = await _h.CompanyAsync(Ct);
        var mainPlace = await _h.PlaceAsync(main, Ct);
        var secondPlace = await _h.PlaceAsync(second, Ct);
        foreach (var company in new[] { main, second })
        {
            await CompanySettingAsync("hrm.employments.concurrent_allowed", company, true);
            await CompanySettingAsync("hrm.sep.recorded_exit_needs_approval", company, false);
        }

        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        async Task<Guid> HireAsync(Guid company, (Guid OrgUnit, Guid Branch) place, bool? concurrent)
        {
            var made = await _h.PostAsync(hr, Employments, new
            {
                personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-100)), concurrent,
                assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var mainJob = await HireAsync(main, mainPlace, null);
        var partTime = await HireAsync(second, secondPlace, true);

        // One human, one user, linked to both employments (one per company, FR-HRM-EMP-17).
        var user = await _h.UserAsync(Ct, null, "employee");
        foreach (var employment in new[] { mainJob, partTime })
        {
            var version = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment);
            var linked = await _h.PutAsync(hr, $"{Employments}/{employment}/user", new { userId = user, rowVersion = version }, Ct);
            Assert.True(linked.Status == HttpStatusCode.OK, linked.Body);
        }

        // The part-time contract ends: the separation completes, the user stays enabled because the main job continues, and no time is recorded as disabled.
        var partTimeExit = await RecordExitAsync(hr, partTime, Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunSeparationJobAsync(rig, worker);
        Assert.Equal("completed", await _h.ScalarAsync<string>("select status from hrm.separations where id = $1", Ct, partTimeExit));
        Assert.Equal("separated", await _h.ScalarAsync<string>("select status from hrm.employments where id = $1", Ct, partTime));
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, user));
        Assert.True(await _h.ScalarAsync<bool>("select user_disabled_at is null from hrm.separations where id = $1", Ct, partTimeExit));

        // The retry pass of the next nights leaves it enabled too.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunSeparationJobAsync(rig, worker);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, user));

        // When the main job ends as well, nothing current remains: the user is disabled.
        var mainExit = await RecordExitAsync(hr, mainJob, Today);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await RunSeparationJobAsync(rig, worker);
        Assert.Equal("disabled", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, user));
        Assert.False(await _h.ScalarAsync<bool>("select user_disabled_at is null from hrm.separations where id = $1", Ct, mainExit));
    }
}
