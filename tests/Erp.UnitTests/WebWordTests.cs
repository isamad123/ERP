using System.Reflection;
using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Forms;
using Erp.Kernel.Contracts.Packs;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;

namespace Erp.UnitTests;

/// <summary>
/// Every word of a closed list that the server can send to a web page has a text there in English and Urdu (slice G22, R-3442; FR-HRM-ATT-07, FR-HRM-SSP-01, FR-HRM-MOB-25).
/// A page asks for <c>prefix.word</c>, and a text that does not exist breaks the whole page. The lists are read from the code or from the data design (the check of the
/// column), so a word that is added without its texts fails here. A page that shows a closed list adds its line.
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
        ("Forms, mine", "forms", "form.context.", () => Constants(typeof(FormValues), "Context")),
        ("HR dashboard, leave", "hrReports", "hrDash.leave.unit.", () => Column("hrm-time.yaml", "hrm.leave_types", "unit")),
        ("Packs", "packs", "packs.type.", PackObjectTypes),
        ("Console, a customer who leaves", "platformLeaving", "leave.stop.", () => Constants(typeof(OffboardingStops))),
        ("Console, a customer who leaves", "platformLeaving", "leave.step.", () => OffboardingSteps.All),
        ("Console, a customer who leaves", "platformLeaving", "leave.found.", () => Constants(typeof(OffboardingFound))),
        ("Console, a customer who leaves", "platformLeaving", "leave.kept.", () => OffboardingKept.All),
        ("Console, a customer who leaves", "platformLeaving", "leave.copy.", () => [CopyStatements.Received, CopyStatements.Declined]),
        ("Console, a customer who leaves", "platformLeaving", "leave.copy.by.", () => [CopyStatements.ByCustomer, CopyStatements.ByVendor]),
        ("Console, a customer who leaves", "platformLeaving", "errors.platform.offboarding.", () => Constants(typeof(OffboardingErrors)).Select(k => k["errors.platform.offboarding.".Length..])),
        ("Console, a move", "platformLeaving", "leave.move.state.", () => Column("control-plane.yaml", "cp.tenant_moves", "status")),
        ("Console, requests", "platformCustomers", "pcc.kind.", () => Constants(typeof(PlatformRequestKinds))),
        ("Console, customers", "platformCustomers", "pcc.status.", () => Column("control-plane.yaml", "cp.tenants", "status")),
        ("The customer's copy", "exports-admin", "port.close.", () => [CopyStatements.Received, CopyStatements.Declined]),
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
