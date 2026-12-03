using System.Text.Json;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Learning;

namespace Erp.UnitTests.Learning;

/// <summary>Slice S1.50b item 7 (training bonds, LND-06, CR-113 Q4): the pure recovery rules, permissions, texts, roles and the approval route. Every figure is a fictional TEST value (AS-4).</summary>
public sealed class BondUnitTests
{
    private static readonly string[] Rules = ["full", "pro_rata"];

    private static BondTerms Bond(string rule, DateOnly from, DateOnly until, decimal amount = 12_000m) => new(Guid.NewGuid(), amount, "PKR", from, until, rule);

    [Theory]
    [InlineData("2026-01-01", "2026-12-31", 12)]
    [InlineData("2026-01-01", "2026-01-31", 1)]
    [InlineData("2026-01-15", "2026-02-14", 1)]
    [InlineData("2026-01-15", "2026-02-13", 0)]
    [InlineData("2026-01-31", "2026-02-27", 0)]
    [InlineData("2026-03-10", "2026-03-09", 0)]
    public void FR_HRM_LND_06_whole_months_count_from_the_first_day_to_the_last_day_inclusive(string from, string last, int months) =>
        Assert.Equal(months, BondRules.WholeMonths(DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture), DateOnly.Parse(last, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void FR_HRM_LND_06_pro_rata_recovers_the_months_not_served_and_full_recovers_the_whole_amount()
    {
        var from = new DateOnly(2026, 1, 1);
        var until = new DateOnly(2026, 12, 31);
        Assert.Equal(9_000m, BondRules.Recover(Bond("pro_rata", from, until), new DateOnly(2026, 3, 31)).Amount); // 3 served, 9 not
        Assert.Equal(12_000m, BondRules.Recover(Bond("pro_rata", from, until), new DateOnly(2025, 12, 1)).Amount); // left before it began: nothing served
        Assert.Equal(1_000m, BondRules.Recover(Bond("pro_rata", from, until), new DateOnly(2026, 11, 30)).Amount);
        Assert.Equal(12_000m, BondRules.Recover(Bond("full", from, until), new DateOnly(2026, 11, 30)).Amount);
        Assert.Equal(4_000m, BondRules.Recover(Bond("pro_rata", from, until, 12_000m), new DateOnly(2026, 8, 31)).Amount);
    }

    [Fact]
    public void FR_HRM_LND_06_an_ended_obligation_recovers_nothing_whatever_the_rule()
    {
        var from = new DateOnly(2026, 1, 1);
        var until = new DateOnly(2026, 12, 31);
        Assert.All(Rules, rule => Assert.Equal(0m, BondRules.Recover(Bond(rule, from, until), until).Amount));
        Assert.False(BondRules.RunsPast(until, until));
        Assert.True(BondRules.RunsPast(until, until.AddDays(-1)));
    }

    [Fact]
    public void FR_HRM_LND_06_amounts_are_exact_decimals_rounded_to_four_places_and_explained()
    {
        var recovery = BondRules.Recover(Bond("pro_rata", new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), 100m), new DateOnly(2026, 1, 31)); // 2 of 3 months: 66.6667
        Assert.Equal(66.6667m, recovery.Amount);
        Assert.Contains(recovery.Steps, s => s.Contains("pro rata", StringComparison.Ordinal));
    }

    [Fact]
    public void FR_HRM_LND_06_the_new_permissions_texts_roles_and_the_waiver_route_are_in_place()
    {
        var root = RepoRoot();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json")));
        var codes = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList();
        Assert.All(BondPermissions.HandWritten, c => Assert.Contains(c, codes));
        foreach (var lang in new[] { "en", "ur" })
        {
            var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, $"src/Modules/Hrm/Erp.Hrm.Contracts/Learning/Localization/learning.{lang}.json")))!;
            Assert.All(BondPermissions.HandWritten, c => Assert.True(texts.ContainsKey("permissions." + c), c));
            foreach (var key in new[] { BondRules.AmountPositive, BondRules.PeriodInvalid, BondRules.RuleInvalid, BondRules.CurrencyInvalid, BondRules.EnrolmentMismatch, BondRules.ReasonRequired, BondRules.NotActive,
                BondRules.WaiverPending, BondRules.OwnBond, BondRules.InSettlement, BondRules.CurrenciesDiffer, BondRules.NoteTooLong })
            {
                Assert.True(texts.ContainsKey(key) && texts[key].Length > 0, key);
            }
        }

        var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json"))).RootElement.GetProperty("roles").EnumerateArray().ToList();
        List<string> Held(string role) => [.. roles.Single(r => r.GetProperty("code").GetString() == role).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        Assert.All(BondPermissions.HandWritten, c => Assert.Contains(c, Held("hr_admin")));
        Assert.All(BondPermissions.HandWritten, c => Assert.DoesNotContain(c, Held("employee")));

        var flow = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json")));
        var type = flow.RootElement.GetProperty("document_types").EnumerateArray().Single(t => t.GetProperty("code").GetString() == BondWaiverFlow.DocumentType);
        Assert.True(type.GetProperty("requires_approval").GetBoolean());
        Assert.Equal("employee", type.GetProperty("subject_fields")[0].GetString());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
