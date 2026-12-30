using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Where a statement asks whether a person's account is active, it also asks whether its last day is over (S1.94b, R-3110): <c>AccountEnd.OpenSql</c>. A file that asks the status only is on the
/// reviewed list with the reason why nothing is done or sent for the person there.
/// </summary>
public sealed partial class AccountEndRuleTests
{
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["DeviceService.cs"] = "names who is told; NotificationConsumer leaves out an account past its last day",
        ["ApiClientService.cs"] = "names who is told; as above",
        ["SecurityAlerts.cs"] = "counts accounts for an alert",
        ["SecurityDashboardService.cs"] = "counts accounts for the page",
        ["AccessConsoleService.cs"] = "counts the holders of a role for the page",
        ["MobileAdminReports.cs"] = "counts accounts for a report",
        ["DeliveryLogService.cs"] = "queues a message again; EmailSendJob asks before it sends",
        ["TenantAdminGuard.cs"] = "counts by the date itself: who has one does not replace the last administrator who stays",
    };

    /// <summary>
    /// G24 (R-3861): <c>AccountEnd.DaySql</c> asks for the last day alone and so counts the limited sign-in of a person who left. Only these may: everywhere else a leaver is nobody to wait for, ask or tell.
    /// </summary>
    private static readonly Dictionary<string, string> CountsLeavers = new(StringComparer.Ordinal)
    {
        ["AccountEnd.cs"] = "the rule itself",
        ["LeaverAccess.cs"] = "whether the limited sign-in is still open",
        ["UserConsoleService.cs"] = "shows whether an account can still sign in",
        ["EmailSendJob.cs"] = "links and codes of the sign-in, and the notices marked for leavers; both asked in the same statement",
        ["NotificationConsumer.cs"] = "the notices marked for leavers; every other one asks OpenSql",
    };

    [Fact]
    public void G24_R3861_only_reviewed_files_count_the_limited_sign_in_of_a_leaver() =>
        Assert.Equal(CountsLeavers.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories).Where(f => !Built().IsMatch(f) && File.ReadAllText(f).Contains("DaySql(", StringComparison.Ordinal))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal));

    [Fact]
    public void S194b_R3110_whoever_asks_for_an_active_account_also_asks_for_its_last_day()
    {
        var asking = Directory.GetFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories).Where(f => !Built().IsMatch(f) && !f.EndsWith(".g.cs", StringComparison.Ordinal))
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).Where(f => Statement().IsMatch(f.Text)).ToList();
        Assert.True(asking.Count > Reviewed.Count, $"only {asking.Count} files found: the statements are written differently now");
        Assert.Empty(asking.Where(f => !Reviewed.ContainsKey(f.Name) && !CountsLeavers.ContainsKey(f.Name) && !f.Text.Contains("AccountEnd.OpenSql(", StringComparison.Ordinal)).Select(f => f.Name));
        Assert.Empty(Reviewed.Keys.Except(asking.Select(f => f.Name), StringComparer.Ordinal)); // an entry nobody needs any more goes
    }

    /// <summary>
    /// The customer's time zone may have a name PostgreSQL does not know (a Windows name; R-3180), so no statement takes one: dates and days are worked out in the application and passed as such.
    /// </summary>
    [Fact]
    public void S194b_R3180_no_statement_gives_the_database_the_name_of_a_time_zone()
    {
        var statements = Directory.GetFiles(RepositoryLayout.Src, "*.*", SearchOption.AllDirectories).Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".sql", StringComparison.Ordinal)) && !Built().IsMatch(f))
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).Where(f => f.Text.Contains("at time zone", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(statements.Count > 10, $"only {statements.Count} files found: the statements are written differently now");
        Assert.Empty(statements.Where(f => NamedZone().IsMatch(f.Text)).Select(f => f.Name));
    }

    [GeneratedRegex("at time zone (?!'{1,2}UTC')|\\btimezone\\(", RegexOptions.IgnoreCase)]
    private static partial Regex NamedZone();

    /// <summary>A reading of iam.users and, before the statement's text ends, the word that it is active; or that word among the columns read, before the table's name.</summary>
    [GeneratedRegex("iam\\.users\\b(?:(?!\"\"\"|;)[\\s\\S]){0,900}?\\bstatus = 'active'|\"select[^\";]*\\bstatus = 'active'(?:(?!\"\"\"|;| from )[\\s\\S]){0,200} from iam\\.users\\b")]
    private static partial Regex Statement();

    [GeneratedRegex(@"[\\/](?:bin|obj)[\\/]")]
    private static partial Regex Built();
}
