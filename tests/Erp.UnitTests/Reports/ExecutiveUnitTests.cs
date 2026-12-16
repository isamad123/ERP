#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Text.Json;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;
using Erp.Hrm.Infrastructure.Reports;
using Erp.Hrm.Infrastructure.Reports.Executive;

namespace Erp.UnitTests.Reports;

/// <summary>
/// The pure rules and the registry of the executive workspace (slice S1.69c; FR-HRM-WSP-27, -28, -31, -32, -33; R-1391, R-1393): the small-group floor, the roll-up to departments, locations and
/// regions, the suppression that keeps a hidden group from being worked out from the others, the exact percentages, and the registry's own checks.
/// </summary>
public sealed class ExecutiveUnitTests
{
    private static readonly Guid UnitA = new("019b0000-0000-7000-8000-00000000000a");
    private static readonly Guid UnitB = new("019b0000-0000-7000-8000-00000000000b");
    private static readonly Guid UnitC = new("019b0000-0000-7000-8000-00000000000c");
    private static readonly Guid Loc1 = new("019b0000-0000-7000-8000-000000000101");
    private static readonly Guid Loc2 = new("019b0000-0000-7000-8000-000000000102");

    private static ExecutiveFact Person(Guid? unit, Guid? location, decimal value = 1, Guid? who = null) =>
        new(who ?? Guid.NewGuid(), 1, unit, location, new Dictionary<string, decimal> { ["people"] = value });

    private static ExecutiveFact Counted(long people, Guid? unit, Guid? location) =>
        new(null, people, unit, location, new Dictionary<string, decimal> { ["people"] = people });

    [Theory]
    [InlineData(0, 5)]
    [InlineData(-3, 5)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(10, 10)]
    public void FR_HRM_WSP_28_the_floor_is_five_while_not_set_and_never_below_two(int setting, int floor) =>
        Assert.Equal(floor, ExecutiveRules.Floor(setting));

    [Fact]
    public void FR_HRM_WSP_28_across_companies_the_strictest_floor_applies() =>
        Assert.Equal(8, ExecutiveRules.Floor([3, 8, 0]));

    [Fact]
    public void FR_HRM_WSP_28_a_person_named_by_several_facts_counts_once_and_counted_facts_add_their_weight()
    {
        var who = Guid.NewGuid();
        Assert.Equal(1 + 7, ExecutiveRules.People([Person(UnitA, Loc1, who: who), Person(UnitA, Loc1, who: who), Counted(7, UnitB, Loc2)]));
    }

    [Fact]
    public void FR_HRM_WSP_28_facts_roll_up_to_departments_locations_and_regions_largest_first()
    {
        var facts = new List<ExecutiveFact> { Counted(6, UnitA, Loc1), Counted(2, UnitB, Loc2), Counted(5, UnitC, Loc2), Counted(1, null, null) };
        string? Region(Guid l) => l == Loc1 ? "TA" : l == Loc2 ? "TB" : null;

        var departments = ExecutiveRules.Roll(facts, ExecutiveLevels.Department, Region);
        Assert.Equal([UnitA.ToString(), UnitC.ToString(), UnitB.ToString(), null], departments.Select(g => g.Key));
        Assert.Equal([6L, 5, 2, 1], departments.Select(g => g.People));

        var regions = ExecutiveRules.Roll(facts, ExecutiveLevels.Region, Region);
        Assert.Equal(["TB", "TA", null], regions.Select(g => g.Key));
        Assert.Equal(7m, regions[0].Values["people"]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ExecutiveRules.Roll(facts, ExecutiveLevels.Individual, Region));
    }

    [Fact]
    public void FR_HRM_WSP_28_a_group_under_the_floor_shows_no_number_and_a_lone_hidden_group_takes_the_next_smallest_with_it()
    {
        var groups = ExecutiveRules.Roll([Counted(6, UnitA, Loc1), Counted(2, UnitB, Loc1), Counted(5, UnitC, Loc1)], ExecutiveLevels.Department, _ => null);
        var shown = ExecutiveRules.Suppress(groups, 5);

        var b = shown.Single(g => g.Key == UnitB.ToString());
        Assert.True(b.Suppressed);
        Assert.Null(b.People);
        Assert.Null(b.Values);

        // Without the second suppression the total (13) less 6 and 5 would give B away: the next smallest group (C, 5) is hidden too.
        Assert.True(shown.Single(g => g.Key == UnitC.ToString()).Suppressed);
        Assert.False(shown.Single(g => g.Key == UnitA.ToString()).Suppressed);
        Assert.Equal(6L, shown.Single(g => g.Key == UnitA.ToString()).People);
    }

    [Fact]
    public void FR_HRM_WSP_28_two_hidden_groups_need_no_further_suppression_and_a_single_group_stands_alone()
    {
        var two = ExecutiveRules.Suppress(ExecutiveRules.Roll([Counted(9, UnitA, null), Counted(2, UnitB, null), Counted(3, UnitC, null)], ExecutiveLevels.Department, _ => null), 5);
        Assert.Equal([false, true, true], two.Select(g => g.Suppressed));

        var alone = ExecutiveRules.Suppress(ExecutiveRules.Roll([Counted(3, UnitA, null)], ExecutiveLevels.Department, _ => null), 5);
        Assert.True(Assert.Single(alone).Suppressed);
        Assert.False(ExecutiveRules.Shown(3, 5));
        Assert.True(ExecutiveRules.Shown(5, 5));
        Assert.True(ExecutiveRules.Shown(0, 5)); // nobody covered: a zero points to nobody
        Assert.True(ExecutiveRules.Shown(0, 5, new Dictionary<string, decimal> { ["events"] = 0 }));
        Assert.False(ExecutiveRules.Shown(0, 5, new Dictionary<string, decimal> { ["events"] = 3 })); // counts with no people behind them are not a zero
    }

    [Theory]
    [InlineData(1, 3, "33.33")]
    [InlineData(2, 3, "66.67")]
    [InlineData(1, 8, "12.50")]
    [InlineData(0, 4, "0.00")]
    [InlineData(5, 5, "100.00")]
    public void FR_HRM_WSP_31_a_rate_is_an_exact_percentage_with_two_places(int part, int whole, string expected) =>
        Assert.Equal(expected, ExecutiveRules.Percent(part, whole));

    [Fact]
    public void FR_HRM_WSP_33_amounts_are_exact_decimal_text_and_a_rate_of_nothing_is_absent()
    {
        Assert.Null(ExecutiveRules.Percent(3, 0));
        Assert.Equal("1234567.891", ExecutiveRules.Exact(1234567.8910m));
        Assert.Equal("0.1", ExecutiveRules.Exact(0.1m));
    }

    [Fact]
    public void FR_HRM_WSP_27_the_trend_months_run_from_the_first_month_to_today_at_most_twelve()
    {
        var months = ExecutiveRules.Months(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 16), 12);
        Assert.Equal(12, months.Count);
        Assert.Equal((new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)), months[1]);
        Assert.Equal(new DateOnly(2026, 12, 31), months[^1].Last);
    }

    // ------------------------------------------------------------------ the registry (item 12, finding 4)

    private static ExecutiveIndicatorRegistry Shipped() => new(HrReportServices.ExecutiveManifest);

    [Fact]
    public void FR_HRM_WSP_27_the_shipped_registry_lists_every_indicator_of_the_requirement_each_with_an_evaluator()
    {
        var registry = Shipped();
        Assert.Equal(
            ["headcount", "active_inactive", "attendance_today", "absenteeism", "leave_utilisation", "distribution", "department_headcount", "task_completion", "field_activity", "workforce_trend", "compensation"],
            registry.Indicators.Select(i => i.Code));
        Assert.All(registry.Indicators, i => Assert.Contains((i.Source, i.Measure), ExecutiveIndicatorRegistry.Evaluators));
        Assert.Equal(ExecutiveIndicatorRegistry.Evaluators.OrderBy(e => e.Source + e.Measure), registry.Indicators.Select(i => (i.Source, i.Measure)).Distinct().OrderBy(e => e.Source + e.Measure));
    }

    [Fact]
    public void FR_HRM_WSP_32_FR_HRM_WSP_33_only_the_salary_figure_is_kept_off_the_phone_and_it_names_its_field_class()
    {
        var registry = Shipped();
        var compensation = registry.Find("compensation")!;
        Assert.Equal("salary", compensation.FieldClass);
        Assert.False(compensation.Cacheable);
        Assert.Null(compensation.Individual);
        Assert.All(registry.Indicators.Where(i => i.Code != "compensation"), i => Assert.True(i.Cacheable && i.FieldClass is null, i.Code));
    }

    [Theory]
    [InlineData("\"source\": \"hr.employees\",\n      \"measure\": \"headcount\"", "\"source\": \"hr.employees\",\n      \"measure\": \"made_up\"")]
    [InlineData("\"levels\": [\"department\", \"location\", \"region\"],\n      \"individual\": { \"report\": \"hr.employee_master\"", "\"levels\": [\"department\", \"individual\"],\n      \"individual\": { \"report\": \"hr.employee_master\"")]
    [InlineData("\"fieldClass\": \"salary\",\n      \"cacheable\": false", "\"fieldClass\": \"salary\",\n      \"cacheable\": true")]
    [InlineData("\"rates\": { \"presentRate\": [\"present\", \"scheduled\"] }", "\"rates\": { \"presentRate\": [\"present\", \"nobody\"] }")]
    public void FR_HRM_WSP_31_an_entry_that_could_describe_a_figure_nobody_calculates_stops_the_registry(string from, string to)
    {
        var json = HrReportServices.ExecutiveManifest;
        Assert.Contains(from, json, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => new ExecutiveIndicatorRegistry(json.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void FR_HRM_WSP_31_every_name_and_definition_has_english_and_urdu_text_and_the_permission_is_declared_and_held_by_hr_and_the_executive_role()
    {
        var root = Root();
        var folder = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Reports/Localization");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "reports.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, "reports.ur.json")))!;
        foreach (var key in Shipped().Indicators.SelectMany(i => new[] { i.NameKey, i.DefinitionKey }).Append("errors.hrm.exec.level_required").Append("errors.hrm.exec.map_purpose_required"))
        {
            Assert.True(en.TryGetValue(key, out var e) && e.Length > 0, key);
            Assert.True(ur.TryGetValue(key, out var u) && u.Length > 0, key);
        }

        var declared = File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"));
        Assert.All(ExecutivePermissions.HandWritten, c => Assert.Contains("\"" + c + "\"", declared, StringComparison.Ordinal));
        using var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")));
        JsonElement Role(string code) => roles.RootElement.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("code").GetString() == code);
        string[] Held(string code) => [.. Role(code).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
        Assert.Contains(ExecutivePermissions.Read, Held("hr_admin"));
        Assert.Equal(["iam.self.manage", ExecutivePermissions.Read], Held("executive")); // reads no record, no map, no salary (findings 7 and 9)
        Assert.Contains(Role("executive").GetProperty("fields").EnumerateArray(), f => f.GetProperty("field").GetString() == "class:salary" && f.GetProperty("access").GetString() == "hidden");
        foreach (var role in new[] { "employee", "line_manager", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver", "recruiter" })
        {
            Assert.DoesNotContain(ExecutivePermissions.Read, Held(role));
        }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir!.FullName;
    }
}
