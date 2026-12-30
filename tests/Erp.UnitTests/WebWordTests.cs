using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Positions;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Contracts.Separations;
using Erp.Kernel.Contracts.Packs;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;

namespace Erp.UnitTests;

/// <summary>
/// Every word of a closed list that the server can send to a web page has a text there in English and Urdu (slice G22, R-3442; FR-HRM-ATT-07, FR-HRM-SSP-01, FR-HRM-MOB-25).
/// A page asks for <c>prefix.word</c>, and a text that does not exist breaks the whole page. The lists are read from the code or from the data design (the check of the
/// column), so a word that is added without its texts fails here. A page that shows a closed list adds its line.
/// <para>A page nobody added is found by itself (slice G33, R-3474): <see cref="G33_a_page_with_most_words_of_a_list_has_every_word_of_it"/> compares every group of texts that a page chooses from by a word
/// with every closed list of the data design.</para>
/// </summary>
[Trait("Requirement", "FR-HRM-ATT-07")]
public sealed class WebWordTests
{
    private static readonly string Repository = Root();

    /// <summary>Which page, where its texts are, how a word becomes a text, and the words.</summary>
    private static readonly (string Page, string Texts, string Prefix, Func<IEnumerable<string>> Words)[] Lists =
    [
        ("My attendance and the kiosk", "attendance", "att.source.", () => Column("hrm-time.yaml", "hrm.attendance_events", "source")),
        ("My attendance and the kiosk", "attendance", "att.direction.", () => Column("hrm-time.yaml", "hrm.attendance_events", "direction")),
        ("Devices, kiosk PINs", "devices", "dev.pin.", () => Constants(typeof(KioskPinModes))),
        ("Devices, kiosk PINs", "devices", "dev.pin.state.", () => KioskPinStates.All),
        ("Devices, kiosk PINs", "devices", "dev.pin.show.", () => KioskPinStates.All),
        ("Devices, punch log", "devices", "dev.source.", () => Column("hrm-time.yaml", "hrm.attendance_events", "source")),
        ("Devices, punch log", "devices", "dev.direction.", () => Column("hrm-time.yaml", "hrm.attendance_events", "direction")),
        ("Exceptions", "requests", "exc.kind.", () => Column("hrm-time.yaml", "hrm.attendance_exceptions", "kind")),
        ("Attendance days", "attendance-days", "atd.result.", () => Column("hrm-time.yaml", "hrm.attendance_days", "result")),
        ("Rosters, checks", "rosters", "ros.check.", () => Constants(typeof(RosterChecks)).Except([RosterChecks.Error, RosterChecks.Warning])),
        ("Rosters, checks", "rosters", "ros.checks.", () => [RosterChecks.Error, RosterChecks.Warning]),
        ("Rosters", "rosters", "ros.status.", () => Column("hrm-time.yaml", "hrm.rosters", "status")),
        ("Holidays", "rosters", "ros.kind.", () => Column("kernel.yaml", "ref.holidays", "kind")),
        ("Rosters", "rosters", "ros.dayType.", () => Column("hrm-time.yaml", "hrm.roster_lines", "day_type")),
        ("Phones of a user", "phones", "phones.state.", () => Constants(typeof(DeviceTrustStates))),
        ("Phones of a user", "phones", "phones.signal.", () => Constants(typeof(DeviceRiskSignals))),
        ("My phones", "phones", "phones.mine.state.", () => Constants(typeof(DeviceTrustStates))),
        ("My profile, my changes", "portal", "me.kind.", () => ChangeKinds.Accepted),
        ("My profile, accounts", "portal", "me.bank.mode.", () => Column("hrm-people.yaml", "hrm.employee_bank_accounts", "payment_mode")),
        ("Bank accounts", "employeeAccounts", "bnk.mode.", () => Column("hrm-people.yaml", "hrm.employee_bank_accounts", "payment_mode")),
        ("Bank accounts", "employeeAccounts", "bnk.kind.", () => Column("hrm-people.yaml", "hrm.employee_bank_accounts", "split_kind")),
        ("My profile, my request about an account", "employeeAccounts", "bnk.req.", () => Column("kernel.yaml", "iam.maker_checker_requests", "status")),
        ("Forms, mine", "forms", "form.context.", () => Constants(typeof(FormValues), "Context")),
        ("Probation reviews", "separations", "sep.form.state.", () => Constants(typeof(ProbationFormStatuses))),
        ("Probation reviews", "separations", "sep.prob.outcome.", () => SeparationStatuses.Outcomes),
        ("My checklist tasks", "checklists", "ck.action.", () => ChecklistActionKinds.All),
        ("HR dashboard, leave", "hrReports", "hrDash.leave.unit.", () => Column("hrm-time.yaml", "hrm.leave_types", "unit")),
        ("Expense claims", "expenses", "expc.flag.", () => ExpenseFlags.All),
        ("Trips", "trips", "trip.entry.", () => Column("hrm-pay.yaml", "hrm.travel_advance_entries", "kind")),
        ("Failed payments", "payments", "payx.failed.account.", () => PaymentTargets.States),
        ("Comparison with the old system", "parallel", "par.class.", () => ParallelClasses.All),
        ("Comparison with the old system", "parallel", "par.status.", () => Column("hrm-pay.yaml", "hrm.parallel_runs", "status")),
        ("Attendance adjustments", "periods", "adj.kind.", () => Column("hrm-time.yaml", "hrm.attendance_adjustments", "kind")),
        ("Attendance adjustments, given back", "periods", "adj.back.", () => Column("hrm-time.yaml", "hrm.attendance_penalties", "action").Concat(Column("hrm-time.yaml", "hrm.attendance_penalties", "kind"))),
        ("Attendance adjustments, due again", "periods", "adj.again.", () => Column("hrm-time.yaml", "hrm.attendance_penalties", "action")),
        ("Packs", "packs", "packs.type.", PackObjectTypes),
        ("Console, a customer who leaves", "platformLeaving", "pcl.stop.", () => Constants(typeof(OffboardingStops))),
        ("Console, a customer who leaves", "platformLeaving", "pcl.step.", () => OffboardingSteps.All),
        ("Console, a customer who leaves", "platformLeaving", "pcl.found.", () => Constants(typeof(OffboardingFound))),
        ("Console, a customer who leaves", "platformLeaving", "pcl.kept.", () => OffboardingKept.All),
        ("Console, a customer who leaves", "platformLeaving", "pcl.copy.", () => [CopyStatements.Received, CopyStatements.Declined]),
        ("Console, a customer who leaves", "platformLeaving", "pcl.copy.by.", () => [CopyStatements.ByCustomer, CopyStatements.ByVendor]),
        ("Console, a customer who leaves", "platformLeaving", "errors.platform.offboarding.", () => Constants(typeof(OffboardingErrors)).Select(k => k["errors.platform.offboarding.".Length..])),
        ("Console, a move", "platformLeaving", "pcl.move.state.", () => Column("control-plane.yaml", "cp.tenant_moves", "status")),
        ("Console, requests", "platformCustomers", "pcc.kind.", () => Constants(typeof(PlatformRequestKinds))),
        ("Console, customers", "platformCustomers", "pcc.status.", () => Column("control-plane.yaml", "cp.tenants", "status")),
        ("The customer's copy", "exports-admin", "port.close.", () => [CopyStatements.Received, CopyStatements.Declined]),
        ("Reviews", "reviews", "rev.type.", () => Column("hrm-talent.yaml", "hrm.review_assignments", "review_type")),
        ("Reviews", "reviews", "rev.status.", () => Column("hrm-talent.yaml", "hrm.review_assignments", "status")),
        ("Reviews", "performance", "perf.participant.", () => Column("hrm-talent.yaml", "hrm.review_participants", "status")),
        ("Location of a punch", "location", "loc.result.", () => Column("hrm-time.yaml", "hrm.location_evidence", "result")),
        ("Assets", "assets", "ast.status.", () => [.. Column("hrm-relations.yaml", "hrm.assets", "status"), .. Column("hrm-relations.yaml", "hrm.asset_issues", "status")]),
        ("Forms, answers", "forms", "form.response.status.", () => Column("hrm-talent.yaml", "hrm.form_responses", "status")),
        ("Task map", "tasks", "tf.map.result.", () => Column("hrm-time.yaml", "hrm.location_evidence", "result")),
        ("Task map", "tasks", "tf.locationEvent.", () => Column("hrm-time.yaml", "hrm.location_evidence", "task_event_kind")),
        ("Task reports", "tasks", "tf.report.", () => TaskReportCodes.All),
        ("Task reports", "tasks", "tf.reports.group.", () => TaskReportCodes.All.SelectMany(TaskReportCodes.GroupsOf)),
        ("Task reports", "tasks", "tf.reports.measure.", () => TaskMeasures.All.Select(m => m.Code)),
        ("Task reports", "tasks", "tf.report.value.", () => [.. Column("hrm-tasks.yaml", "hrm.tasks", "status"), .. Column("hrm-tasks.yaml", "hrm.tasks", "priority"), .. Column("hrm-tasks.yaml", "hrm.task_activity", "kind")]),
        ("Offers", "recruitmentOffers", "off.pay.", () => Constants(typeof(OfferPayStates))),
        ("Offers", "recruitmentOffers", "off.move.", () => Constants(typeof(OfferMoveStates))),
        ("Reorganisations", "postools", "ptl.rs.status.", () => Constants(typeof(RestructureRules), "Status")),
        ("Reorganisations", "postools", "ptl.rs.kind.", () => RestructureKinds.All),
        ("Hire from an offer", "employees", "emp.offer.paid.", () => Constants(typeof(OfferPayStates)).Except([OfferPayStates.None])), // the page says nothing about pay the offer does not name
    ];

    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var list in Lists)
        {
            data.Add(list.Page, list.Prefix, "en");
            data.Add(list.Page, list.Prefix, "ur");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void G22_every_word_the_server_can_send_has_its_text(string page, string prefix, string language)
    {
        var list = Lists.Single(l => l.Page == page && l.Prefix == prefix);
        using var texts = JsonDocument.Parse(File.ReadAllText(Path.Combine(Repository, "web", "packages", "i18n", "messages", $"{list.Texts}.{language}.json")));
        var words = list.Words().Distinct(StringComparer.Ordinal).ToList();
        Assert.True(words.Count > 1, $"{page}: the list behind {prefix} was not found");
        Assert.All(words, word => Assert.True(texts.RootElement.TryGetProperty(prefix + word, out var text) && !string.IsNullOrWhiteSpace(text.GetString()), $"{page}: no text {prefix}{word} in {list.Texts}.{language}.json"));
    }

    /// <summary>The lists the code offers are the ones the database accepts, so either may be read.</summary>
    [Fact]
    public void G22_the_lists_of_the_code_are_whole()
    {
        Assert.Equal(Column("hrm-time.yaml", "hrm.attendance_events", "source").Order(StringComparer.Ordinal), AttendanceSources.All.Order(StringComparer.Ordinal));
        Assert.Equal(Column("kernel.yaml", "iam.devices", "trust_state").Order(StringComparer.Ordinal), DeviceTrustStates.All.Order(StringComparer.Ordinal));
        Assert.Equal(Constants(typeof(RosterChecks)).Except([RosterChecks.Error, RosterChecks.Warning]), RosterChecks.Kinds.AsEnumerable());
    }

    /// <summary>
    /// Groups of texts that hold most words of a list of the data design and rightly not all of them, each with the reason. A new page that is reported here shows words the server can send without a text:
    /// give it the missing texts, or add it here with the reason why the missing words never reach the page.
    /// </summary>
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["alive.status."] = "the live status of today (DashboardRules), not the result of a day",
        ["alw.kind."] = "the report lists earnings, benefits and reimbursements only",
        ["apm.state."] = "the choices of the filter",
        ["blk.item."] = "a failed line is shown as blocked",
        ["car.status."] = "the candidate's own words (received, not selected), made by CareersService",
        ["cas.files.scan."] = "any other state is shown as other",
        ["cas.note.add."] = "the entries a person can add; the rest are written by the system",
        ["cas.result."] = "how a request ended: a running one has no result",
        ["co.fy.explain."] = "the actions of the page",
        ["co.fy.move."] = "the actions of the page",
        ["cpl.filter."] = "the choices of the filter",
        ["cpl.freq."] = "how often a duty comes back (ComplianceRules)",
        ["docs.class."] = "a type of document is personal or restricted (VaultRules)",
        ["docs.status."] = "a removed entry is in no answer",
        ["early.status."] = "a word without a text is shown as it is",
        ["early.who."] = "the choices of the form",
        ["engine.history.action."] = "every other action is shown as a change",
        ["form.role."] = "the three roles of a form (FormRoles)",
        ["hrRep.groupBy."] = "the choices of the form",
        ["keys.state."] = "the state of a change of keys (FieldKeyRotation)",
        ["lcal.status."] = "the calendar shows waiting and approved leave only",
        ["lic.state."] = "the states a licence in force can have; any other word is shown as it is",
        ["lrn.session."] = "no session is ever set to full or in progress",
        ["mgr.status."] = "the team holds people in service only",
        ["mgr.today.status."] = "the live status of today (DashboardRules), not the result of a day",
        ["pay.gratuity.status."] = "the four answers of the gratuity calculation (GratuityStatuses)",
        ["pcc.licence."] = "the states a licence in force can have, or none",
        ["pcc.op."] = "the states of a console operation (PlatformOperationRegistry)",
        ["pcp.windowState."] = "the states of a registration window",
        ["pos.strength.col."] = "the columns of the report",
        ["pos.strength.group."] = "the choices of the form",
        ["ptl.card.status."] = "the two reasons to block a card",
        ["routes.actions.when."] = "the four moments an action can have",
        ["routes.step.mode."] = "how many must approve a step",
        ["sec.archive.state."] = "the three verdicts the page makes itself",
        ["self.sent.status."] = "a word without a text is shown as it is",
        ["sep.prob.filter."] = "the choices of the filter",
        ["stl.my.status."] = "a cancelled settlement is not shown to the person",
        ["tf.assign.kind."] = "the choices of the form",
        ["tf.vis.party."] = "who sees a task (TaskVisibilityRules)",
        ["tpl.format."] = "the choices of the form",
        ["users.activity."] = "every other action is shown as a change",
    };

    [Fact]
    public void G33_a_page_with_most_words_of_a_list_has_every_word_of_it()
    {
        var lists = DesignLists();
        Assert.True(lists.Count > 300, $"only {lists.Count} lists were found in the data design");
        var texts = Directory.EnumerateFiles(Path.Combine(Repository, "web", "packages", "i18n", "messages"), "*en.json").SelectMany(f =>
        {
            using var file = JsonDocument.Parse(File.ReadAllText(f));
            return file.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        }).ToHashSet(StringComparer.Ordinal);
        var beginnings = ChosenByAWord();
        Assert.True(beginnings.Count > 400, $"only {beginnings.Count} groups of texts were found in the pages");
        var found = new List<string>();
        foreach (var beginning in beginnings)
        {
            var words = texts.Where(t => t.StartsWith(beginning, StringComparison.Ordinal)).Select(t => t[beginning.Length..]).Where(w => !w.Contains('.', StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            if (words.Count < 2 || Lists.Any(l => l.Prefix == beginning) || lists.Any(l => l.Words.SetEquals(words)))
            {
                continue; // checked by its own line, or the words of a list exactly
            }

            // Most words of a list, and most of the texts are words of it; when the texts hold another list whole, only a list that holds all of them counts.
            var whole = lists.Any(l => l.Words.IsSubsetOf(words));
            var near = lists.Where(l => !l.Words.IsSubsetOf(words)).Select(l => (l.Name, l.Words, Shared: l.Words.Count(words.Contains)))
                .Where(l => l.Shared >= 2 && 2 * l.Shared >= l.Words.Count && (whole ? l.Shared == words.Count : 2 * l.Shared >= words.Count))
                .OrderByDescending(l => (double)l.Shared / l.Words.Union(words).Count()).ThenBy(l => l.Name, StringComparer.Ordinal).ToList();
            if (near.Count > 0 && !Reviewed.ContainsKey(beginning))
            {
                found.Add($"{beginning}<word> looks like {near[0].Name}, without a text for {string.Join(", ", near[0].Words.Except(words))}");
            }
        }

        Assert.True(found.Count == 0, string.Join('\n', found));
        Assert.All(Reviewed.Keys, r => Assert.Contains(r, beginnings));
    }

    /// <summary>The beginnings of texts that a page completes with a word: <c>t(`beginning.${word}`)</c>.</summary>
    private static HashSet<string> ChosenByAWord() =>
        new[] { Path.Combine("web", "apps", "web", "src"), Path.Combine("web", "packages", "engine", "src") }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(Repository, d), "*.ts*", SearchOption.AllDirectories)).Where(f => !f.Contains(".test.", StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"`([a-z][A-Za-z0-9]*\.(?:[A-Za-z0-9_-]+\.)*)\$\{[^}]*\}`").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Every closed list of the data design: the enumerations of the columns and the statuses of the records.</summary>
    private static List<(string Name, HashSet<string> Words)> DesignLists()
    {
        var lists = new List<(string, HashSet<string>)>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Repository, "docs", "data-design"), "*.yaml"))
        {
            var table = "";
            foreach (var line in File.ReadLines(file).Select(l => l.TrimStart()))
            {
                if (line.StartsWith("- table:", StringComparison.Ordinal))
                {
                    table = line.Split(':', 2)[1].Trim();
                }
                else if (Regex.Match(line, @"^(?:- \[(\w+), ""enum\(([^)]*)\)|(status): \[([^\]]*)\])") is { Success: true } m)
                {
                    var words = (m.Groups[2].Success ? m.Groups[2] : m.Groups[4]).Value.Split(',').Select(w => w.Trim()).ToHashSet(StringComparer.Ordinal);
                    if (words.Count > 1)
                    {
                        lists.Add(($"{table}.{(m.Groups[1].Success ? m.Groups[1] : m.Groups[3]).Value}", words));
                    }
                }
            }
        }

        return lists;
    }

    /// <summary>The words a class declares as constants.</summary>
    private static IEnumerable<string> Constants(Type type, string startsWith = "") =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.StartsWith(startsWith, StringComparison.Ordinal)).Select(f => (string)f.GetRawConstantValue()!);

    /// <summary>The words a column of the data design accepts: <c>- [column, "enum(a,b)", ...]</c> under its table.</summary>
    private static List<string> Column(string file, string table, string column)
    {
        var inside = false;
        foreach (var line in File.ReadLines(Path.Combine(Repository, "docs", "data-design", file)))
        {
            if (line.TrimStart().StartsWith("- table:", StringComparison.Ordinal))
            {
                inside = line.Split(':', 2)[1].Trim() == table;
            }
            else if (inside && line.TrimStart().StartsWith($"{column}: [", StringComparison.Ordinal))
            {
                return [.. line[(line.IndexOf('[') + 1)..line.IndexOf(']')].Split(',').Select(w => w.Trim())]; // the status of a record: "status: [draft, published]"
            }
            else if (inside && line.TrimStart().StartsWith($"- [{column},", StringComparison.Ordinal))
            {
                var from = line.IndexOf("enum(", StringComparison.Ordinal) + 5;
                return [.. line[from..line.IndexOf(')', from)].Split(',').Select(w => w.Trim())];
            }
        }

        return [];
    }

    /// <summary>The kinds of object a pack can hold: one per handler of the kernel and of HR.</summary>
    private static IEnumerable<string> PackObjectTypes() =>
        new[] { typeof(Erp.Kernel.Infrastructure.Packs.PackInstaller).Assembly, Assembly.Load("Erp.Hrm.Infrastructure") }.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IPackObjectHandler)))
            .Select(t => ((IPackObjectHandler)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t)).ObjectType);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
