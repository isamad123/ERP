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

    private static readonly Guid CompanyX = new("019b0000-0000-7000-8000-0000000000c1");
    private static readonly Guid UnitD = new("019b0000-0000-7000-8000-00000000000d");

    private static Func<ExecutiveFact, Guid?> OneCompany => _ => CompanyX;

    private static List<ExecutiveFact> People(int count, Guid unit, Guid location, decimal absent = 0) =>
        [.. Enumerable.Range(0, count).Select(_ => new ExecutiveFact(Guid.NewGuid(), 1, unit, location, new Dictionary<string, decimal> { ["people"] = 1, ["absent"] = absent }))];

    [Fact]
    public void S169c_review_H1_a_department_hidden_by_the_floor_cannot_be_asked_for_alone_or_subtracted_through_another_level()
    {
        // The review's case at floor 5: A 6 at L1, B 2 at L2, C 5 at L2.
        List<ExecutiveFact> facts = [.. People(6, UnitA, Loc1), .. People(2, UnitB, Loc2, absent: 3), .. People(5, UnitC, Loc2)];
        var pattern = ExecutiveRules.Protect(facts, OneCompany, 5);
        Assert.Equal([(CompanyX, (Guid?)UnitA, (Guid?)Loc1)], pattern.KeptCells); // B is pooled, and C joins the pool so that B is not the total less the rest

        var whole = ExecutiveRules.Shape(facts, pattern, null, 5);
        Assert.False(whole.Suppressed);
        Assert.Equal(13, ExecutiveRules.People(whole.Total)); // the whole figure still equals its list

        // Department C alone (dashboard?unitId=C) shows nothing; so does location L2; the location level lists L2 as hidden and gives B and C only as one rest of 7.
        Assert.True(ExecutiveRules.Shape(facts, pattern, f => f.UnitId == UnitC, 5).Suppressed);
        Assert.True(ExecutiveRules.Shape(facts, pattern, f => f.LocationId == Loc2, 5).Suppressed);
        var byLocation = ExecutiveRules.Groups(whole, ExecutiveLevels.Location, _ => null, 5, 200);
        Assert.Equal(6, byLocation.Listed.Single(g => g.Key == Loc1.ToString()).People);
        Assert.True(byLocation.Listed.Single(g => g.Key == Loc2.ToString()).Suppressed);
        Assert.Equal(7, byLocation.Rest!.People);
        Assert.Equal(6, byLocation.Rest.Values!["absent"]); // B's absences only ever inside the seven
    }

    [Fact]
    public void S169c_review_H1_a_small_cell_cannot_be_reached_by_crossing_departments_with_locations_even_with_known_empty_cells()
    {
        // A works only at L1 (everybody knows), B has 1 person at L1 and 5 at L2, C works only at L2. Department and location margins alone would give B's one person at L1 as L1 less A.
        List<ExecutiveFact> facts = [.. People(6, UnitA, Loc1), .. People(1, UnitB, Loc1, absent: 4), .. People(5, UnitB, Loc2), .. People(6, UnitC, Loc2)];
        var pattern = ExecutiveRules.Protect(facts, OneCompany, 5);
        var whole = ExecutiveRules.Shape(facts, pattern, null, 5);
        var l1 = ExecutiveRules.Shape(facts, pattern, f => f.LocationId == Loc1, 5);
        var a = ExecutiveRules.Shape(facts, pattern, f => f.UnitId == UnitA, 5);
        Assert.Equal(ExecutiveRules.Sum(a.Total)["absent"], ExecutiveRules.Sum(l1.Total)["absent"]); // L1 less A is nothing: B's person at L1 is in no place answer
        Assert.True(l1.Partial);
        Assert.Equal(18, ExecutiveRules.People(whole.Total));
    }

    /// <summary>
    /// Every answer the API can give (the whole view, each department, location, region and their pairs, each at every level with its rest) is checked against the guarantee of R-1399:
    /// a published figure covers every pooled fact of a company or none of them, never covers a hidden company, and every kept cell and every pool reaches the floor. So no difference of
    /// published figures can isolate anything smaller than a kept cell or a whole pool.
    /// </summary>
    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 5)]
    [InlineData(3, 3)]
    [InlineData(4, 2)]
    [InlineData(5, 5)]
    [InlineData(6, 4)]
    public void S169c_review_H1_no_published_figure_splits_a_pool_or_a_hidden_company(int seed, int floor)
    {
        var random = new Random(seed);
        Guid[] units = [UnitA, UnitB, UnitC, UnitD];
        Guid[] locations = [Loc1, Loc2, new("019b0000-0000-7000-8000-000000000103")];
        Guid[] companies = [CompanyX, new("019b0000-0000-7000-8000-0000000000c2")];
        string? Region(Guid l) => l == Loc1 ? "TA" : "TB";
        var facts = new List<ExecutiveFact>();
        foreach (var unit in units)
        {
            foreach (var location in locations)
            {
                facts.AddRange(People(random.Next(0, 3) == 0 ? 0 : random.Next(1, 9), unit, location, absent: random.Next(0, 4)));
            }
        }

        Guid? CompanyOf(ExecutiveFact f) => f.UnitId == UnitD ? companies[1] : companies[0];
        var pattern = ExecutiveRules.Protect(facts, CompanyOf, floor);
        foreach (var cell in facts.Where(pattern.Keeps).GroupBy(f => (f.UnitId, f.LocationId)))
        {
            Assert.True(ExecutiveRules.People(cell) >= floor);
        }

        var pools = facts.Where(f => pattern.Shows(f) && !pattern.Keeps(f)).GroupBy(CompanyOf).ToList();
        Assert.All(pools, pool => Assert.True(ExecutiveRules.People(pool) >= floor, "a pool under the floor"));

        void Check(IEnumerable<ExecutiveFact> figure)
        {
            var covered = figure.ToHashSet();
            Assert.DoesNotContain(covered, f => !pattern.Shows(f));
            foreach (var pool in pools)
            {
                var inside = pool.Count(covered.Contains);
                Assert.True(inside == 0 || inside == pool.Count(), "a figure splits a pool");
            }
        }

        var places = new List<Func<ExecutiveFact, bool>?> { null };
        places.AddRange(units.Select(u => (Func<ExecutiveFact, bool>?)(f => f.UnitId == u)));
        places.AddRange(locations.Select(l => (Func<ExecutiveFact, bool>?)(f => f.LocationId == l)));
        places.AddRange(new[] { "TA", "TB" }.Select(r => (Func<ExecutiveFact, bool>?)(f => f.LocationId is { } l && Region(l) == r)));
        places.AddRange(units.SelectMany(u => locations.Select(l => (Func<ExecutiveFact, bool>?)(f => f.UnitId == u && f.LocationId == l))));
        foreach (var place in places)
        {
            var shape = ExecutiveRules.Shape(facts, pattern, place, floor);
            if (shape.Suppressed)
            {
                continue;
            }

            Check(shape.Total);
            foreach (var level in ExecutiveLevels.Aggregated)
            {
                var key = ExecutiveRules.KeyOf(level, Region);
                var groups = ExecutiveRules.Groups(shape, level, Region, floor, 2);
                foreach (var g in groups.Listed.Where(g => !g.Suppressed))
                {
                    Check(shape.Kept.Where(f => key(f) == g.Key));
                    Assert.True(g.People >= floor);
                }

                if (groups.Rest is { Suppressed: false })
                {
                    var listed = groups.Listed.Where(g => !g.Suppressed).Select(g => g.Key).ToHashSet();
                    Check(shape.Pooled.Concat(shape.Kept.Where(f => !listed.Contains(key(f)))));
                }
            }
        }
    }

    [Fact]
    public void S169c_review_H1_a_company_under_the_floor_is_left_out_of_the_all_companies_figure()
    {
        var other = new Guid("019b0000-0000-7000-8000-0000000000c2");
        List<ExecutiveFact> facts = [.. People(8, UnitA, Loc1), .. People(2, UnitD, Loc2)];
        var pattern = ExecutiveRules.Protect(facts, f => f.UnitId == UnitD ? other : CompanyX, 5);
        var whole = ExecutiveRules.Shape(facts, pattern, null, 5);
        Assert.Equal(8, ExecutiveRules.People(whole.Total));
        Assert.True(whole.Partial);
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
    [InlineData("\"fieldClass\": \"salary\",\n      \"cacheable\": false", "\"fieldClass\": \"salry\",\n      \"cacheable\": false")] // review L2: a misspelt class
    [InlineData("\"fieldClass\": \"salary\",\n      \"cacheable\": false", "\"cacheable\": false")] // review L2: the pay figure without its class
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
        Assert.Equal(["iam.self.manage", ExecutivePermissions.Read], Held("executive").Where(p => !p.StartsWith("ntf.", StringComparison.Ordinal))); // beside its own notices (R-3261): // reads no record, no map, no salary (findings 7 and 9)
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
