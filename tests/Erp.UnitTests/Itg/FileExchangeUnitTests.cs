using Erp.Kernel.Application.Itg;

namespace Erp.UnitTests.Itg;

/// <summary>Scheduled file exchange (slice S1.74d, FR-KRN-INT-06, R-2070 to R-2076): the pure rules of folders, names, times and retries.</summary>
public sealed class FileExchangeUnitTests
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private static DateTimeOffset Utc(int d, int h, int min) => new(2027, 3, d, h, min, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, "")]
    [InlineData("  ", "")]
    [InlineData("in", "in")]
    [InlineData("bank/in/", "bank/in")]
    [InlineData("بینک/اندر", "بینک/اندر")]
    public void FR_KRN_INT_06_a_folder_inside_the_customers_own_is_allowed(string? value, string expected) => Assert.Equal(expected, FileExchangeRules.Folder(value));

    [Theory]
    [InlineData("/etc")]
    [InlineData("..")]
    [InlineData("in/../../other")]
    [InlineData("in/./x")]
    [InlineData("in//x")]
    [InlineData("~/x")]
    [InlineData("C:/x")]
    [InlineData("in\\..\\x")]
    [InlineData("in/x\u0000y")]
    [InlineData("in /x")]
    [InlineData("in/.. /x")]
    [InlineData("archive")]
    [InlineData("in/Archive/old")]
    public void FR_KRN_INT_06_a_path_that_could_leave_the_folder_or_read_the_archive_is_refused(string value) => Assert.Null(FileExchangeRules.Folder(value));

    [Theory]
    [InlineData("staff.csv", "*.csv", true)]
    [InlineData("STAFF.CSV", "staff*.csv", true)]
    [InlineData("staff-01.xlsx", "staff-??.xlsx", true)]
    [InlineData("staff-1.xlsx", "staff-??.xlsx", false)]
    [InlineData("a.b.csv", "a*b*.csv", true)]
    [InlineData("other.csv", "staff*", false)]
    [InlineData("staff.exe", "*", false)]
    [InlineData("staff.csv.part", "*", false)]
    [InlineData("staff.csv.tmp", "*", false)]
    [InlineData(".hidden.csv", "*", false)]
    [InlineData("../staff.csv", "*", false)]
    public void FR_KRN_INT_06_only_finished_csv_and_excel_files_that_fit_the_pattern_are_taken(string name, string pattern, bool taken) => Assert.Equal(taken, FileExchangeRules.Takes(name, pattern));

    [Fact]
    public void FR_KRN_INT_06_no_pattern_makes_the_match_slow()
    {
        // A backtracking match of this needs more steps than there is time for; this one is bounded by the product of the lengths.
        Assert.False(FileExchangeRules.Takes(new string('a', 240) + ".csv", string.Concat(Enumerable.Repeat("a*", 39)) + "b"));
    }

    [Theory]
    [InlineData("*.csv", true)]
    [InlineData("in/*.csv", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    public void FR_KRN_INT_06_a_pattern_names_files_never_folders(string pattern, bool allowed) => Assert.Equal(allowed, FileExchangeRules.IsPattern(pattern));

    [Fact]
    public void FR_KRN_INT_06_a_delivery_keeps_its_name_when_repeated_and_two_runs_of_one_moment_never_share_one()
    {
        var at = Utc(9, 20, 30);
        var (one, two) = (Guid.CreateVersion7(at), Guid.CreateVersion7(at));
        var name = FileExchangeRules.OutboundName("staff", at, Karachi, one, "csv");
        Assert.StartsWith("staff-20270310-0130-", name, StringComparison.Ordinal);
        Assert.Equal(name, FileExchangeRules.OutboundName("staff", at, Karachi, one, "csv"));
        Assert.NotEqual(name, FileExchangeRules.OutboundName("staff", at, Karachi, two, "csv"));
        Assert.NotEqual(FileExchangeRules.ArchiveName("a.csv", at, one), FileExchangeRules.ArchiveName("a.csv", at, two));
        Assert.True(FileExchangeRules.IsSegment(FileExchangeRules.ArchiveName(new string('x', 251) + ".csv", at, one)));
    }

    [Fact]
    public void FR_KRN_INT_06_an_hourly_exchange_runs_at_its_minute_and_the_others_follow_the_report_schedules()
    {
        Assert.Equal(Utc(9, 12, 15), FileExchangeRules.NextRun("hourly", "00:15", null, null, Karachi, Utc(9, 12, 0)));
        Assert.Equal(Utc(9, 13, 15), FileExchangeRules.NextRun("hourly", "00:15", null, null, Karachi, Utc(9, 12, 15)));
        Assert.Equal(Utc(10, 3, 0), FileExchangeRules.NextRun("daily", "08:00", null, null, Karachi, Utc(9, 12, 0)));
        Assert.Null(FileExchangeRules.TimingProblem("hourly", "00:15", null, null));
        Assert.Equal("run_time", FileExchangeRules.TimingProblem("hourly", "25:00", null, null));
        Assert.Equal("weekday", FileExchangeRules.TimingProblem("weekly", "08:00", null, null));
        Assert.Equal("frequency", FileExchangeRules.TimingProblem("yearly", "08:00", null, null));
    }

    [Fact]
    public void FR_KRN_INT_06_an_unreached_server_is_tried_three_times_more_and_then_the_run_has_failed()
    {
        var now = Utc(9, 12, 0);
        Assert.Equal([now.AddMinutes(5), now.AddMinutes(30), now.AddMinutes(120), null], Enumerable.Range(1, 4).Select(i => FileExchangeRules.NextAttempt(i, now)));
    }

    [Fact]
    public void FR_KRN_INT_06_a_host_key_is_pinned_by_its_sha256_fingerprint_only()
    {
        var plain = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()).TrimEnd('=');
        Assert.Equal(plain, FileExchangeRules.Fingerprint("SHA256:" + plain));
        Assert.Equal(plain, FileExchangeRules.Fingerprint(plain + "="));
        Assert.All(new[] { null, "", "SHA256:", "MD5:16:27:ac:a5:76:28:2d:36:63:1b:56:4d:eb:df:a6:48", plain[..42], plain + "A" }, v => Assert.Null(FileExchangeRules.Fingerprint(v)));
    }
}
