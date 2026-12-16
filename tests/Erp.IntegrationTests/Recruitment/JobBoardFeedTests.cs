#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Xml.Linq;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The posting feed for job boards through the real careers service (slice S1.66d item 24; slice S1.66 finding 10): the published public postings only, each with its own id and address,
/// the text sanitised, JSON or XML as asked, nothing of an internal, draft or closed posting, nothing about a candidate, and the same gate as the careers page.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-REC-02")]
public sealed class JobBoardFeedTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(CareersPosting Open, CareersPosting Internal, CareersPosting Closed)> PostingsAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        await using var o = await OwnerAsync(_h);
        await CareersSupport.EnableAsync(o, Ct);
        var open = await CareersSupport.PostingAsync(o, company, Ct, "published", "Feed open " + Guid.NewGuid().ToString("N")[..6]);
        await CareersSupport.ExecAsync(o, "update hrm.job_postings set description = '<p>Good <b>job</b></p><script>alert(1)</script><img src=x onerror=alert(2)>' where id = $1", Ct, open.Posting);
        var inside = await CareersSupport.PostingAsync(o, company, Ct, "published", "Feed internal " + Guid.NewGuid().ToString("N")[..6]);
        await CareersSupport.ExecAsync(o, "update hrm.job_postings set internal_only = true where id = $1", Ct, inside.Posting);
        var closed = await CareersSupport.PostingAsync(o, company, Ct, "closed", "Feed closed " + Guid.NewGuid().ToString("N")[..6]);
        return (open, inside, closed);
    }

    [Fact]
    public async Task FR_HRM_REC_02_the_json_feed_lists_the_public_published_postings_with_sanitised_text_and_their_own_addresses()
    {
        var (open, inside, closed) = await PostingsAsync();
        var feed = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/feed");
        Assert.True(feed.Status == HttpStatusCode.OK, feed.Body);
        Assert.Equal("application/json", feed.Raw!.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=60", feed.Raw.Headers.CacheControl!.ToString());
        var items = feed.Json.GetProperty("postings").EnumerateArray().ToList();
        var mine = items.Single(i => i.GetProperty("id").GetString() == open.PublicId);
        Assert.Equal(open.Title, mine.GetProperty("title").GetString());
        Assert.EndsWith("/careers/" + open.PublicId, mine.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("http", mine.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.Contains("Good", mine.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("script", mine.GetProperty("description").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", mine.GetProperty("description").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(items, i => i.GetProperty("id").GetString() == inside.PublicId);
        Assert.DoesNotContain(items, i => i.GetProperty("id").GetString() == closed.PublicId);
        Assert.DoesNotContain("\"email\"", feed.Body, StringComparison.OrdinalIgnoreCase); // nothing of a candidate or an application is in a feed
    }

    [Fact]
    public async Task FR_HRM_REC_02_the_xml_feed_is_well_formed_and_a_format_that_is_not_made_is_refused()
    {
        var (open, inside, _) = await PostingsAsync();
        var feed = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/feed?format=xml");
        Assert.True(feed.Status == HttpStatusCode.OK, feed.Body);
        Assert.Equal("application/xml", feed.Raw!.Content.Headers.ContentType!.MediaType);
        var xml = XDocument.Parse(feed.Body);
        var posting = xml.Root!.Elements("posting").Single(p => (string?)p.Attribute("id") == open.PublicId);
        Assert.Equal(open.Title, (string?)posting.Element("title"));
        Assert.DoesNotContain(xml.Root.Elements("posting"), p => (string?)p.Attribute("id") == inside.PublicId);
        Assert.Equal(HttpStatusCode.BadRequest, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/feed?format=rss")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PublicAsync(_h, HttpMethod.Get, $"{Pub}/feed?format=json%0d%0aX-Evil:1")).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_02_a_customer_with_the_careers_page_closed_has_no_feed()
    {
        await PostingsAsync();
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.SetAsync(o, "hrm.rec.careers_enabled", "false", Ct);
        }

        var closed = await PublicAsync(_h, HttpMethod.Get, $"{Pub}/feed");
        Assert.Equal(HttpStatusCode.NotFound, closed.Status);
        await using var again = await OwnerAsync(_h);
        await CareersSupport.SetAsync(again, "hrm.rec.careers_enabled", "true", Ct);
    }
}
