#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// For whom a job is, made by the shipped recruiter role through the API (G15, R-3530; FR-HRM-REC-02, -15, FR-HRM-MOB-110, -111): until now a job for own people existed only where a test wrote it into
/// the database. And the days of a job as days of the company (R-3532).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-15")]
public sealed class PostingAudienceTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<PartBRig> RigAsync()
    {
        var rig = await PartBRig.CreateAsync(_h);
        await using var c = await OwnerAsync(_h);
        await CareersSupport.EnableAsync(c, Ct);
        return rig;
    }

    private async Task<(Guid Id, string PublicId)> DraftAsync(PartBRig rig, object more)
    {
        var body = System.Text.Json.JsonSerializer.SerializeToNode(more)!.AsObject();
        body["requisitionId"] = rig.Posting.Requisition;
        body["templateCode"] = "standard";
        var made = await _h.PostAsync(rig.Recruiter, $"{Staff}/postings", body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return (made.Json.GetProperty("id").GetGuid(), made.Json.GetProperty("publicId").GetString()!);
    }

    private async Task<Answer> WriteAsync(PartBRig rig, Guid posting, HttpMethod method, string path, object body)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(body)!.AsObject();
        node["rowVersion"] = await rig.VersionAsync("job_postings", posting);
        return method == HttpMethod.Put ? await _h.PutAsync(rig.Recruiter, $"{Staff}/postings/{posting}{path}", node, Ct) : await _h.PostAsync(rig.Recruiter, $"{Staff}/postings/{posting}{path}", node, Ct);
    }

    private async Task<bool> OwnSeeAsync(PartBRig rig, Guid posting) =>
        (await _h.GetAsync(rig.First.User, "/api/hrm/me/internal-jobs?pageSize=200", Ct)).Json.GetProperty("items").EnumerateArray().Any(i => i.GetProperty("id").GetGuid() == posting);

    private async Task<bool> PublicSeesAsync(string publicId)
    {
        var one = (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/postings/{publicId}")).Status == HttpStatusCode.OK;
        var list = (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/postings?pageSize=50")).Body.Contains(publicId, StringComparison.Ordinal);
        var feed = (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/feed")).Body.Contains(publicId, StringComparison.Ordinal);
        Assert.True(one == list && list == feed, "the page, the list and the feed of the careers page disagree");
        return one;
    }

    [Fact]
    public async Task FR_HRM_REC_15_G15_a_recruiter_makes_a_job_for_own_people_and_the_careers_page_never_shows_it()
    {
        var rig = await RigAsync();
        var (id, publicId) = await DraftAsync(rig, new { audience = "internal" });
        Assert.False(await OwnSeeAsync(rig, id)); // a draft is shown to nobody
        Assert.Equal(HttpStatusCode.OK, (await WriteAsync(rig, id, HttpMethod.Post, "/publish", new { })).Status);
        Assert.True(await OwnSeeAsync(rig, id));
        Assert.False(await PublicSeesAsync(publicId));

        // The employee applies, and the application is the recruiter's like any other.
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, rig.First.Employment);
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = "email_work", ["value"] = $"own-{Guid.NewGuid():N}@company.test", ["is_primary"] = true }, Ct);
        var applied = await _h.PostAsync(rig.First.User, $"/api/hrm/me/internal-jobs/{id}/apply", new { noticeVersion = CareersSupport.NoticeVersion, consent = true }, Ct);
        Assert.True(applied.Status == HttpStatusCode.Created, applied.Body);
        var seen = await _h.GetAsync(rig.Recruiter, $"{Staff}/applications?companyId={rig.Company}&postingId={id}", Ct);
        Assert.Equal(1, seen.Json.GetProperty("total").GetInt32());

        // It can still be opened to everybody later, by a day; the day it comes the careers page shows it.
        var opened = await WriteAsync(rig, id, HttpMethod.Put, string.Empty, new { audience = "internal_first", publicOn = Iso(await TodayAsync()) });
        Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        Assert.True(await PublicSeesAsync(publicId));
        Assert.True(await OwnSeeAsync(rig, id));
    }

    [Fact]
    public async Task FR_HRM_REC_15_G15_own_people_first_and_the_careers_page_from_the_day_on()
    {
        var rig = await RigAsync();
        var today = await TodayAsync();
        var (id, publicId) = await DraftAsync(rig, new { audience = "internal_first", publicOn = Iso(today.AddDays(3)), closesOn = Iso(today.AddDays(10)) });
        Assert.Equal(HttpStatusCode.OK, (await WriteAsync(rig, id, HttpMethod.Post, "/publish", new { })).Status);
        Assert.True(await OwnSeeAsync(rig, id));
        Assert.False(await PublicSeesAsync(publicId));

        // The day begins at midnight in the company's own time zone (Pakistan), five hours before the world's.
        var midnight = new DateTimeOffset(today.AddDays(3).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(5)).ToUniversalTime();
        _h.Clock.Advance(midnight.AddMinutes(-1) - _h.Clock.UtcNow);
        Assert.False(await PublicSeesAsync(publicId));
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await PublicSeesAsync(publicId));
        Assert.True(await OwnSeeAsync(rig, id));

        // Once it is there it stays there.
        var back = await WriteAsync(rig, id, HttpMethod.Put, string.Empty, new { audience = "internal" });
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.posting.audience_fixed"), (back.Status, back.Json.GetProperty("title").GetString()));
        var later = await WriteAsync(rig, id, HttpMethod.Put, string.Empty, new { publicOn = Iso(today.AddDays(6)) });
        Assert.Equal("errors.hrm.posting.audience_fixed", later.Json.GetProperty("title").GetString());
    }

    [Fact]
    public async Task FR_HRM_REC_15_G15_the_public_day_is_asked_for_lies_ahead_and_comes_before_the_closing_day()
    {
        var rig = await RigAsync();
        var today = await TodayAsync();
        async Task<string> RefusedAsync(object body, string field)
        {
            var node = System.Text.Json.JsonSerializer.SerializeToNode(body)!.AsObject();
            node["requisitionId"] = rig.Posting.Requisition;
            var answer = await _h.PostAsync(rig.Recruiter, $"{Staff}/postings", node, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            return answer.Json.GetProperty("errors").GetProperty(field)[0].GetString()!;
        }

        Assert.Equal("errors.hrm.field.required", await RefusedAsync(new { audience = "internal_first" }, "publicOn"));
        Assert.Equal("errors.hrm.posting.public_in_past", await RefusedAsync(new { audience = "internal_first", publicOn = Iso(today.AddDays(-1)) }, "publicOn"));
        Assert.Equal("errors.hrm.posting.public_after_closing", await RefusedAsync(new { audience = "internal_first", publicOn = Iso(today.AddDays(5)), closesOn = Iso(today.AddDays(4)) }, "publicOn"));
        Assert.Equal("errors.hrm.recruitment.invalid_value", await RefusedAsync(new { audience = "friends" }, "audience"));

        // On a published job too: a closing day before the public day would leave the careers page without the job it was promised.
        var (first, _) = await DraftAsync(rig, new { audience = "internal_first", publicOn = Iso(today.AddDays(5)), closesOn = Iso(today.AddDays(9)) });
        Assert.Equal(HttpStatusCode.OK, (await WriteAsync(rig, first, HttpMethod.Post, "/publish", new { })).Status);
        var early = await WriteAsync(rig, first, HttpMethod.Put, string.Empty, new { closesOn = Iso(today.AddDays(3)) });
        Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.posting.public_after_closing"), (early.Status, early.Json.GetProperty("errors").GetProperty("closesAt")[0].GetString()));
        Assert.Equal(HttpStatusCode.OK, (await WriteAsync(rig, first, HttpMethod.Put, string.Empty, new { closesOn = Iso(today.AddDays(6)) })).Status);

        // A published job for everybody is never taken back to own people.
        var (id, _) = await DraftAsync(rig, new { });
        Assert.Equal(HttpStatusCode.OK, (await WriteAsync(rig, id, HttpMethod.Post, "/publish", new { })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await WriteAsync(rig, id, HttpMethod.Put, string.Empty, new { audience = "internal" })).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-02")]
    public async Task FR_HRM_REC_02_G15_a_job_ends_with_the_companys_own_day_and_is_shown_with_the_day_that_was_typed()
    {
        var rig = await RigAsync();
        var last = (await TodayAsync()).AddDays(9);
        var (id, publicId) = await DraftAsync(rig, new { closesOn = Iso(last) });
        Assert.Equal(HttpStatusCode.OK, (await WriteAsync(rig, id, HttpMethod.Post, "/publish", new { })).Status);
        Assert.Equal(Iso(last), (await _h.GetAsync(rig.Recruiter, $"{Staff}/postings/{id}", Ct)).Json.GetProperty("closesOn").GetString());
        Assert.Equal(Iso(last), (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/postings/{publicId}")).Json.GetProperty("closesOn").GetString());
        var end = new DateTimeOffset(last.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(5)).ToUniversalTime();
        _h.Clock.Advance(end.AddMinutes(-1) - _h.Clock.UtcNow);
        Assert.True(await PublicSeesAsync(publicId));
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await PublicSeesAsync(publicId));
    }

    /// <summary>Today in the company's time zone (the test customer's is Pakistan's).</summary>
    private Task<DateOnly> TodayAsync() => Task.FromResult(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime));
}
