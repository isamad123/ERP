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

    [Fact]
    public void S194b_R3110_whoever_asks_for_an_active_account_also_asks_for_its_last_day()
    {
        var asking = Directory.GetFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories).Where(f => !Built().IsMatch(f) && !f.EndsWith(".g.cs", StringComparison.Ordinal))
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).Where(f => Statement().IsMatch(f.Text)).ToList();
        Assert.True(asking.Count > Reviewed.Count, $"only {asking.Count} files found: the statements are written differently now");
        Assert.Empty(asking.Where(f => !Reviewed.ContainsKey(f.Name) && !f.Text.Contains("AccountEnd.OpenSql(", StringComparison.Ordinal)).Select(f => f.Name));
        Assert.Empty(Reviewed.Keys.Except(asking.Select(f => f.Name), StringComparer.Ordinal)); // an entry nobody needs any more goes
    }

    /// <summary>A reading of iam.users and, before the statement's text ends, the word that it is active.</summary>
    [GeneratedRegex("iam\\.users\\b(?:(?!\"\"\"|;)[\\s\\S]){0,900}?\\bstatus = 'active'")]
    private static partial Regex Statement();

    [GeneratedRegex(@"[\\/](?:bin|obj)[\\/]")]
    private static partial Regex Built();
}
