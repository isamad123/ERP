using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.IntegrationTests.Tenancy.Isolation;

namespace Erp.IntegrationTests.Devices;

/// <summary>
/// The mobile surface as a whole (slice S1.76b, finding 6; FR-HRM-MSEC-08, API-05, API-14), judged from the running host's own endpoints and the app's own source: every address
/// the app calls is an endpoint of the isolation suite's inventory, so it is probed between customers on every pull request; it needs a signed-in person and a named permission
/// unless it is a reviewed step before a session or is held to the signed-in person's own data; and every mobile command is declared in a module's manifest.
/// </summary>
public sealed partial class MobileEndpointTests
{
    /// <summary>What the app calls before a session exists or after it ended. A new entry is a security decision: note it in the mobile security review, kept privately by the product owner (R-2640).</summary>
    private static readonly HashSet<string> BeforeASession = new(StringComparer.Ordinal)
    {
        "/api/iam/auth/sign-in", "/api/iam/auth/mfa", "/api/iam/auth/mfa/email-code", "/api/iam/auth/password-change", "/api/iam/auth/refresh", "/api/iam/auth/device-wipe",
        "/api/public/tenant-endpoint",
    };

    /// <summary>
    /// Signed-in endpoints that ask for no permission because they answer or change the signed-in person's own things only. Reviewed list: a new address of the app without a
    /// permission fails here until its owner rule is checked.
    /// </summary>
    private static readonly HashSet<string> OwnOnly = new(StringComparer.Ordinal)
    {
        "POST /api/iam/auth/sign-out", // ends the caller's own session only (S1.05); it must work before roles exist
    };

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-05")]
    [Trait("Requirement", "FR-HRM-API-14")]
    public void FR_HRM_MSEC_08_API_14_S176b_every_address_the_app_calls_is_a_probed_endpoint_that_asks_for_a_person_and_a_permission()
    {
        var used = AppAddresses();
        Assert.True(used.Count > 120, $"only {used.Count} addresses were read from the app's source");
        var problems = new List<string>();
        foreach (var address in used.Order(StringComparer.Ordinal))
        {
            var hits = EndpointInventory.All.Where(e => Same(address, e.Pattern)).ToList();
            if (hits.Count == 0)
            {
                problems.Add($"{address}: the server has no such endpoint");
            }

            foreach (var e in hits)
            {
                if (e.Kind == EndpointKind.Unclassified)
                {
                    problems.Add($"{e.Key}: the isolation suite cannot probe it");
                }

                if (e.Anonymous && !BeforeASession.Contains(e.Pattern))
                {
                    problems.Add($"{e.Key}: answers without a signed-in person");
                }

                if (!e.Anonymous && string.IsNullOrEmpty(e.Permission) && !OwnOnly.Contains(e.Key))
                {
                    problems.Add($"{e.Key}: names no permission");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
        Assert.Subset(used, BeforeASession); // the reviewed list holds nothing the app no longer calls
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-05")]
    public void FR_HRM_MSEC_08_S176b_every_mobile_command_is_declared_and_never_an_approval_or_money_action_offline()
    {
        var declared = Directory.EnumerateFiles(Path.Combine(Root(), "src"), "mobile-commands.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("commands").EnumerateArray().Select(c => c.Clone()))
            .ToDictionary(c => c.GetProperty("code").GetString()!, StringComparer.Ordinal);
        var commands = EndpointInventory.All.Where(e => e.MobileCommand is not null).ToList();
        Assert.True(commands.Count >= 10, $"only {commands.Count} mobile commands were found");
        Assert.All(commands, e =>
        {
            Assert.False(e.Anonymous, e.Key + " answers without a signed-in person");
            Assert.False(string.IsNullOrEmpty(e.Permission) && !OwnOnly.Contains(e.Key) && e.SyncKind is null, e.Key + " names no permission");
            Assert.True(declared.ContainsKey(e.MobileCommand!), e.Key + " is not declared in a manifest");
        });
        Assert.All(declared.Values, c => Assert.False(c.GetProperty("offline").GetBoolean() && c.GetProperty("kind").GetString() is "approval" or "money", c.GetRawText()));
    }

    /// <summary>The paths written in the app's source, with every inserted value as <c>{}</c>; what follows a value that is not a whole path segment is a query and is left out.</summary>
    private static HashSet<string> AppAddresses()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in new[] { "mobile/packages/api-client/src", "mobile/apps/app/src" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), folder.Replace('/', Path.DirectorySeparatorChar)), "*.ts*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(".test.", StringComparison.Ordinal)))
            {
                // A file names its area once (const ROOT = '/api/hrm') and builds its addresses on it, sometimes through a second constant.
                var text = File.ReadAllText(file);
                for (var pass = 0; pass < 2; pass++)
                {
                    foreach (Match c in Base().Matches(text))
                    {
                        var inserted = "${" + c.Groups[1].Value + "}";
                        if (text.Contains(inserted + "/", StringComparison.Ordinal))
                        {
                            text = text.Replace(c.Value, string.Empty, StringComparison.Ordinal); // an area, not an address of its own
                        }

                        text = text.Replace(inserted, c.Groups[2].Value, StringComparison.Ordinal);
                    }
                }

                foreach (Match m in Address().Matches(text))
                {
                    var path = Inserted().Replace(m.Groups[1].Value, "{}").Split('?')[0];
                    var cut = QueryInsert().Match(path);
                    path = (cut.Success ? path[..(cut.Index + 1)] : path).TrimEnd('/');
                    if (path.Count(c => c == '/') >= 2 && !path.Contains('$', StringComparison.Ordinal) && !path.Contains('*', StringComparison.Ordinal)) // a star stands in a comment only
                    {
                        found.Add(path);
                    }
                }
            }
        }

        return found;
    }

    private static bool Same(string address, string pattern)
    {
        var a = address.Split('/');
        var p = pattern.TrimEnd('/').Split('/');
        return a.Length == p.Length && a.Zip(p).All(x => x.First == "{}" || x.Second.StartsWith('{') || string.Equals(x.First, x.Second, StringComparison.OrdinalIgnoreCase));
    }

    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Erp.sln")))
        {
            d = d.Parent;
        }

        return d?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }

    [GeneratedRegex("""const ([A-Z_]+) = [`'](/api/[^`'$]+)[`']""")]
    private static partial Regex Base();

    [GeneratedRegex("""[`'"](/api/(?:[^`'"?$\s]|\$\{(?:[^{}`]|`[^`]*`)*\})*)""")]
    private static partial Regex Address();

    [GeneratedRegex("""\$\{(?:[^{}`]|`[^`]*`)*\}""")]
    private static partial Regex Inserted();

    [GeneratedRegex("""[^/]\{\}""")]
    private static partial Regex QueryInsert();
}
