using System.Text.Json;
using System.Xml.Linq;
using Erp.Hrm.Application.Recruitment;

namespace Erp.UnitTests.Recruitment;

/// <summary>The pure rules of recruitment part d (slice S1.66d): the retention date of an ended application, the cap of wrong codes, the file feed and the internal posting window.</summary>
public sealed class PartDUnitTests
{
    private static readonly DateTimeOffset Ended = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 30)]
    [InlineData(-5, 30)]
    [InlineData(10, 30)] // never fewer than the 30-day floor of the privacy notice
    [InlineData(30, 30)]
    [InlineData(180, 180)]
    public void BR_12_a_posting_that_never_closes_makes_the_applications_own_end_the_start_of_retention(int configured, int days) =>
        Assert.Equal(Ended.AddDays(days), OfferRules.RetentionDateOfEnded(Ended, configured));

    [Fact]
    public void FR_HRM_REC_10_the_cap_of_wrong_codes_per_link_is_a_whole_life_limit_above_the_per_code_and_per_hour_ones()
    {
        Assert.Equal(20, OfferRules.WrongCodesPerLink);
        Assert.True(OfferRules.WrongCodesPerLink > RecruitmentRules.CodeAttempts);
        Assert.True(OfferRules.WrongCodesPerLink < RecruitmentRules.CodeAttempts * RecruitmentRules.CodesPerHour); // under what the hourly limits alone allow in an hour
    }

    [Theory]
    [InlineData("published", true, true, true)]
    [InlineData("published", false, true, false)] // a public posting is not an internal one
    [InlineData("draft", true, true, false)]
    [InlineData("closed", true, true, false)]
    public void FR_HRM_REC_15_an_internal_posting_takes_applications_only_while_published_and_inside_its_dates(string status, bool internalOnly, bool inside, bool expected)
    {
        var now = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset? opens = inside ? now.AddDays(-1) : now.AddDays(1);
        Assert.Equal(expected, RecruitmentRules.AcceptingInternal(status, internalOnly, opens, now.AddDays(5), now));
        Assert.False(RecruitmentRules.AcceptingInternal("published", true, now.AddDays(1), null, now)); // not open yet
        Assert.False(RecruitmentRules.AcceptingInternal("published", true, null, now, now)); // closes at this moment
    }

    private static readonly JobBoardPosting[] Postings =
    [
        new("a".PadRight(32, 'a'), "Clerk <b>& more</b>", "<p>Good job</p>", "Lahore", "Finance", "permanent", "en", new DateTimeOffset(2027, 2, 1, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero), "https://x.test/careers/aaa"),
        new("b".PadRight(32, 'b'), "Ctrl\u0001 and 😀 and lone \ud800", "<p>Text</p>", null, null, null, "ur", new DateTimeOffset(2027, 2, 2, 8, 0, 0, TimeSpan.Zero), null, "https://x.test/careers/bbb"),
    ];

    [Fact]
    public void FR_HRM_REC_02_the_file_feed_json_carries_each_posting_with_its_own_id_and_address()
    {
        var feed = new FileFeedPublisher().Build(Postings, "json");
        Assert.StartsWith("application/json", feed.ContentType, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(feed.Body);
        var items = doc.RootElement.GetProperty("postings").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("Clerk <b>& more</b>", items[0].GetProperty("title").GetString()); // JSON carries text as it is; the page escapes it, a board reads a title
        Assert.Equal("https://x.test/careers/aaa", items[0].GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("closesAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("location").ValueKind);
    }

    [Fact]
    public void FR_HRM_REC_02_the_file_feed_xml_is_well_formed_whatever_the_text_and_leaves_out_empty_values()
    {
        var feed = new FileFeedPublisher().Build(Postings, "xml");
        Assert.StartsWith("application/xml", feed.ContentType, StringComparison.Ordinal);
        var xml = XDocument.Parse(feed.Body); // well formed: the angle brackets, the ampersand, the control character and the lone surrogate did not break it
        var items = xml.Root!.Elements("posting").ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("Clerk <b>& more</b>", (string?)items[0].Element("title"));
        Assert.Contains("😀", (string?)items[1].Element("title"), StringComparison.Ordinal);
        Assert.DoesNotContain("\u0001", (string?)items[1].Element("title"), StringComparison.Ordinal);
        Assert.Null(items[1].Element("location"));
        Assert.Null(items[1].Element("closesAt"));
        Assert.Equal(new string('b', 32), (string?)items[1].Attribute("id"));
    }

    [Fact]
    public void FR_HRM_REC_02_the_file_feed_knows_its_code_and_formats_and_an_unknown_format_gives_json()
    {
        var publisher = new FileFeedPublisher();
        Assert.Equal("file_feed", publisher.Code);
        Assert.Equal(["json", "xml"], publisher.Formats);
        Assert.StartsWith("application/json", publisher.Build([], "anything").ContentType, StringComparison.Ordinal);
        Assert.Equal("{\"postings\":[]}", publisher.Build([], "json").Body);
    }

    [Fact]
    public void FR_HRM_REC_14_the_report_codes_are_the_export_types_of_the_export_centre()
    {
        Assert.Equal(6, RecruitmentReportCodes.All.Count);
        Assert.All(RecruitmentReportCodes.All, c => Assert.Equal("hrm.rpt_rec_" + c, RecruitmentReportCodes.ExportType(c)));
        Assert.Equal(RecruitmentReportCodes.All.Count, RecruitmentReportCodes.All.Distinct().Count());
    }
}
