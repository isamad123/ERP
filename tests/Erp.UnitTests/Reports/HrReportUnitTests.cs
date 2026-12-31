#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;

namespace Erp.UnitTests.Reports;

/// <summary>The date rules of the birthdays report and the declarations of the standard HR reports and the report catalogue of slice S1.51a (FR-HRM-RPT-02, RPT-04, GHR-06).</summary>
public sealed class HrReportUnitTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static JsonDocument Catalogue() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/report-catalogue.json")));

    [Fact]
    public void FR_HRM_RPT_02_the_window_of_a_birthday_report_holds_every_month_and_day_and_wraps_the_new_year()
    {
        var days = CelebrationRules.MonthDays(new DateOnly(2026, 12, 29), 6);
        Assert.Equal(new[] { "01-03", "12-29", "12-30", "12-31", "01-01", "01-02" }.Order(StringComparer.Ordinal), days.Order(StringComparer.Ordinal));
        Assert.Equal(366, CelebrationRules.MonthDays(new DateOnly(2028, 1, 1), 366).Count); // a leap year has 29 February
        Assert.Equal(366, CelebrationRules.MonthDays(new DateOnly(2027, 1, 1), 365).Count); // a year without 29 February still matches it, on 28 February
    }

    [Fact]
    public void FR_HRM_RPT_02_29_february_is_celebrated_on_28_february_in_a_year_without_it_and_a_past_day_this_year_falls_next_year()
    {
        Assert.Contains("02-29", CelebrationRules.MonthDays(new DateOnly(2027, 2, 27), 3));
        Assert.DoesNotContain("02-29", CelebrationRules.MonthDays(new DateOnly(2028, 2, 27), 1));
        Assert.Equal(new DateOnly(2027, 2, 28), CelebrationRules.NextOccurrence(new DateOnly(1996, 2, 29), new DateOnly(2027, 1, 10)));
        Assert.Equal(new DateOnly(2028, 2, 29), CelebrationRules.NextOccurrence(new DateOnly(1996, 2, 29), new DateOnly(2027, 3, 1)));
        Assert.Equal(new DateOnly(2026, 12, 31), CelebrationRules.NextOccurrence(new DateOnly(1990, 12, 31), new DateOnly(2026, 12, 31)));
        Assert.Equal(new DateOnly(2027, 1, 2), CelebrationRules.NextOccurrence(new DateOnly(1990, 1, 2), new DateOnly(2026, 12, 20)));
    }

    [Fact]
    public void FR_HRM_RPT_02_every_report_has_an_export_type_and_the_codes_are_unique()
    {
        Assert.Equal(6, HrReportCodes.All.Count);
        Assert.Equal(HrReportCodes.All.Count, HrReportCodes.All.Distinct().Count());
        Assert.All(HrReportCodes.All, c => Assert.Equal("hrm.rpt_hr_" + c, HrReportCodes.ExportType(c)));
    }

    [Fact]
    public void FR_HRM_RPT_02_the_catalogue_lists_every_report_once_with_a_declared_permission_a_real_view_and_texts_in_both_languages()
    {
        var root = Root();
        using var catalogue = Catalogue();
        var entries = catalogue.RootElement.GetProperty("entries").EnumerateArray().ToList();
        var codes = entries.Select(e => e.GetProperty("code").GetString()!).ToList();
        Assert.Equal(codes.Count, codes.Distinct().Count());
        foreach (var report in HrReportCodes.All)
        {
            Assert.Contains("hr." + report, codes);
        }

        var permissions = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        var rules = File.ReadAllText(Path.Combine(root, "tools/Erp.CodeGen/rules.yaml"));
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Reports/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "reports.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "reports.ur.json")))!;
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        foreach (var e in entries)
        {
            var permission = e.GetProperty("permission").GetString()!;
            Assert.True(permissions.Contains("\"" + permission + "\"", StringComparison.Ordinal), permission);
            var source = e.GetProperty("source").GetString()!;
            if (source.StartsWith("hrm.rpt_", StringComparison.Ordinal))
            {
                Assert.True(rules.Contains("create or replace view " + source + " ", StringComparison.Ordinal), source + " is declared in rules.yaml");
            }

            if (e.GetProperty("kind").GetString() == "report")
            {
                Assert.StartsWith("hrm.rpt_", e.GetProperty("exportType").GetString(), StringComparison.Ordinal); // a tile is not exported: its drill-down report is
            }
            else if (e.GetProperty("kind").GetString() == "executive")
            {
                // S1.69d: the executive reporting of 13A.4 is a set of indicators of the executive workspace (aggregated, not exported), opened with the executive permission.
                Assert.Equal(string.Empty, e.GetProperty("exportType").GetString());
                Assert.StartsWith("/api/hrm/executive/dashboard?codes=", e.GetProperty("api").GetString(), StringComparison.Ordinal);
                Assert.Equal("hrm.executive_dashboard.read", permission);
            }
            else
            {
                Assert.Equal(string.Empty, e.GetProperty("exportType").GetString());
                Assert.Equal("/api/hrm/hr-dashboard", e.GetProperty("api").GetString());
            }

            Assert.True(en.ContainsKey(e.GetProperty("nameKey").GetString()!) && ur.ContainsKey(e.GetProperty("nameKey").GetString()!), e.GetProperty("nameKey").GetString());
            Assert.True(en.ContainsKey(e.GetProperty("descriptionKey").GetString()!) && ur.ContainsKey(e.GetProperty("descriptionKey").GetString()!), e.GetProperty("descriptionKey").GetString());
        }

        Assert.All(ur, p => Assert.Matches(@"\p{IsArabic}", p.Value));
        foreach (var key in new[] { "errors.hrm.report.group_unknown", "errors.hrm.report.range_order", "errors.hrm.report.range_too_long", "errors.hrm.report.days_out_of_range", "errors.hrm.report.age_order", "errors.hrm.report.age_not_permitted" })
        {
            Assert.True(en.ContainsKey(key), key);
        }
    }

    [Fact]
    public void FR_HRM_RPT_04_the_permission_is_declared_described_in_both_languages_and_held_by_hr_and_the_line_manager_only()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Reports/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "reports.en.json")))!;
        Assert.All(HrReportPermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        var declared = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        Assert.All(HrReportPermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));
        using var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")));
        string[] Held(string code) => [.. roles.RootElement.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        Assert.Contains(HrReportPermissions.Read, Held("hr_admin"));
        Assert.Contains(HrReportPermissions.Read, Held("line_manager"));
        foreach (var role in new[] { "employee", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver" })
        {
            Assert.DoesNotContain(HrReportPermissions.Read, Held(role));
        }
    }

    [Fact]
    public void FR_HRM_GHR_06_FR_HRM_RPT_04_the_hr_reporting_views_and_row_classes_have_no_pay_or_salary_column_and_read_hr_tables_only()
    {
        var root = Root();
        var rules = File.ReadAllText(Path.Combine(root, "tools/Erp.CodeGen/rules.yaml"));
        var views = Regex.Matches(rules, @"create or replace view (hrm\.rpt_hr_\w+)", RegexOptions.None, TimeSpan.FromSeconds(5));
        Assert.Equal(6, views.Count); // the five of S1.51 and the movements that count an exit by the last working day (G35)
        var forbidden = new[] { "salary", "pay_", "wage", "amount", "ctc", "bonus", "allowance", "compensation", "bank", "iban", "tax" };
        var foreign = new[] { "org.", "iam.", "ntf.", "doc.", "wf.", "cfg.", "itg.", "ref." };
        foreach (Match view in views)
        {
            var text = rules[view.Index..rules.IndexOf(';', view.Index + 200)];
            foreach (var word in forbidden)
            {
                Assert.DoesNotContain(word, text.Replace("hrm.", string.Empty, StringComparison.Ordinal).Replace("'salary_revision'", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase); // the movements view names the kind it leaves out
            }

            Assert.All(foreign, f => Assert.DoesNotContain(" " + f, text, StringComparison.Ordinal)); // no join to another module's schema (D-10, CR-113)
        }

        var rows = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Reports/HrReportRows.cs"));
        foreach (Match column in Regex.Matches(rows, @"\[Column\(""(\w+)""\)\]", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            Assert.All(forbidden, word => Assert.DoesNotContain(word, column.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
        }
    }
}
