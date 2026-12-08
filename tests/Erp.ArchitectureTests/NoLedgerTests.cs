using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>D-43 (slice S1.45): until Finance exists a financial effect is an accounting event and a journal export file. No ledger, chart of accounts or posted-entry table exists.</summary>
[Trait("Requirement", "FR-KRN-INT-12")]
[Trait("Requirement", "FR-ADM-INT-07")]
public sealed partial class NoLedgerTests
{
    private static readonly string[] ExportTables = ["itg.account_mappings", "itg.accounting_events", "itg.accounting_event_exports", "itg.journal_exports"];

    private static List<string> DesignTables()
    {
        var folder = Path.Combine(RepositoryLayout.Root, "docs", "data-design");
        return [.. Directory.GetFiles(folder, "*.yaml").SelectMany(f => TableName().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))];
    }

    [Fact]
    public void D43_the_data_design_has_no_ledger_chart_of_accounts_or_posted_entry_table()
    {
        var banned = new Regex(@"(^(gl|fin|acc)\.)|chart_of_accounts|gl_accounts|general_ledger|journal_entries|journal_entry|trial_balance|posted_entr", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var found = DesignTables().Where(t => banned.IsMatch(t)).ToList();
        Assert.True(found.Count == 0, "Ledger tables are not allowed before Finance (D-43): " + string.Join(", ", found));
    }

    [Fact]
    public void D43_the_account_mapping_and_journal_tables_are_the_export_tables_of_the_kernel_and_nothing_else_in_itg_is_a_journal()
    {
        var tables = DesignTables();
        Assert.All(ExportTables, t => Assert.Contains(t, tables));
        Assert.DoesNotContain(tables, t => t.StartsWith("hrm.", StringComparison.Ordinal) && (t.Contains("journal", StringComparison.Ordinal) || t.Contains("account_mapping", StringComparison.Ordinal)));
        Assert.Equal(ExportTables.Order(StringComparer.Ordinal), tables.Where(t => t.StartsWith("itg.", StringComparison.Ordinal) && (t.Contains("journal", StringComparison.Ordinal) || t.Contains("account", StringComparison.Ordinal))).Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"^- table:\s+(\S+)", RegexOptions.Multiline)]
    private static partial Regex TableName();
}
