using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Every link of an approval request (<c>workflow.json</c>), of a notice (<c>notification-events.json</c>) and of the payloads the modules write themselves opens a page of the web (S1.74d, R-2693, R-2694):
/// an address of the menu manifests and, below an area of several pages (<c>/x/*</c>), an address that page's own file knows. A wrong one shows "Page not found" to the person who decides.
/// </summary>
[Trait("Requirement", "FR-HRM-NTF-07")]
public sealed partial class LinkTests
{
    private static readonly string Web = Path.Combine(RepositoryLayout.Root, "web", "apps", "web", "src", "modules");

    [Fact]
    public void FR_HRM_NTF_07_every_link_of_an_approval_request_or_a_notice_opens_a_page()
    {
        var screens = Screens();
        Assert.True(screens.Count > 180, $"{screens.Count} pages read from the menu manifests");
        var links = ManifestLinks().Concat(WrittenLinks()).ToList();
        Assert.True(links.Count(l => l.From == "workflow.json") >= 40, "the links of workflow.json were not read");
        Assert.True(links.Count(l => l.From == "notification-events.json") >= 25, "the links of notification-events.json were not read");
        Assert.True(links.Count(l => l.From.EndsWith(".cs", StringComparison.Ordinal)) >= 35, "the links written in code were not read");
        var wrong = links.Where(l => !Opens(l.Link, screens)).Select(l => $"{l.From}: {l.Link}").Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(wrong.Count == 0, "These links open no page of the web:" + Environment.NewLine + string.Join(Environment.NewLine, wrong));
    }

    [Theory]
    [InlineData("/payroll/runs/{document_id}", true)]
    [InlineData("/time/overtime/{document_id}", true)]
    [InlineData("/people/employees/bulk/{document_id}", true)]
    [InlineData("/learning/compliance?tab=bonds", true)]
    [InlineData("/", true)]
    [InlineData("/pay/runs/{document_id}", false)]
    [InlineData("/pay/loans", false)]
    [InlineData("/hr/positions/restructures/{document_id}", false)] // the area exists, a page of that name does not
    [InlineData("/payroll/increments/{document_id}", false)] // one page without pages below it
    [InlineData("/payroll/runs/", true)]
    public void FR_HRM_NTF_07_the_comparison_tells_a_page_from_a_wrong_address(string link, bool opens) => Assert.Equal(opens, Opens(link, Screens()));

    private static bool Opens(string link, IReadOnlyList<(string Id, string Path)> screens)
    {
        var path = Placeholder().Replace(link, "x").Split('?', '#')[0];
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        foreach (var (id, pattern) in screens)
        {
            if (!pattern.EndsWith("/*", StringComparison.Ordinal))
            {
                if (Matches(pattern, path))
                {
                    return true;
                }

                continue;
            }

            var area = pattern[..^2];
            if (path == area || (path.StartsWith(area + "/", StringComparison.Ordinal) && Below(id, path[(area.Length + 1)..])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the page's own file knows the address below its area: one of its routes, or it reads the rest itself (<c>useParams()['*']</c>).</summary>
    private static bool Below(string screen, string rest)
    {
        foreach (var map in new[] { "hrm.ts", "kernel.ts" })
        {
            var text = File.ReadAllText(Path.Combine(Web, map));
            var component = Regex.Match(text, $@"^  '?{Regex.Escape(screen)}'?: (\w+)", RegexOptions.Multiline | RegexOptions.CultureInvariant).Groups[1].Value;
            if (component.Length == 0)
            {
                continue;
            }

            var file = Regex.Match(text, $@"^const {component} = lazy\(\(\) => import\('\./([^']+)'\)", RegexOptions.Multiline | RegexOptions.CultureInvariant).Groups[1].Value;
            Assert.True(file.Length > 0, $"the file of the page {screen} was not found in {map}");
            var page = File.ReadAllText(Path.Combine(Web, file + ".tsx"));
            return RestRead().IsMatch(page) || Route().Matches(page).Any(m => Matches(m.Groups[1].Value, rest));
        }

        return false;
    }

    private static bool Matches(string pattern, string path)
    {
        var expression = string.Join('/', pattern.Split('/').Select(p => p == "*" ? ".*" : p.StartsWith(':') ? "[^/]+" : Regex.Escape(p)));
        return Regex.IsMatch(path, $"^{expression}$", RegexOptions.CultureInvariant);
    }

    private static List<(string Id, string Path)> Screens()
    {
        // The pages outside the menu (sign-in, the public job pages) stand in the router itself.
        var result = Route().Matches(File.ReadAllText(Path.Combine(Web, "..", "app", "App.tsx"))).Select(m => m.Groups[1].Value).Where(p => p.StartsWith('/')).Select(p => ("app", p)).ToList();
        foreach (var menu in Manifests("menu.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(menu));
            Walk(document.RootElement, e =>
            {
                if (e.TryGetProperty("id", out var id) && e.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
                {
                    result.Add((id.GetString()!, path.GetString()!));
                }
            });
        }

        return result;
    }

    private static List<(string From, string Link)> ManifestLinks()
    {
        var result = new List<(string, string)>();
        foreach (var (name, key) in new[] { ("workflow.json", "link"), ("notification-events.json", "link_template") })
        {
            foreach (var file in Manifests(name))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                Walk(document.RootElement, e =>
                {
                    if (e.TryGetProperty(key, out var link) && link.ValueKind == JsonValueKind.String)
                    {
                        result.Add((name, link.GetString()!));
                    }
                });
            }
        }

        return result;
    }

    /// <summary>The links the modules put into an event's payload (<c>["link"] = …</c>) and into the open items of a leaver.</summary>
    private static List<(string From, string Link)> WrittenLinks() =>
        [.. Directory.GetFiles(RepositoryLayout.Src, "*.cs", SearchOption.AllDirectories).Where(Source)
            .SelectMany(f => File.ReadLines(f).Where(l => l.Contains("[\"link\"] =", StringComparison.Ordinal) || l.Contains("SeparationOpenItem(", StringComparison.Ordinal))
                .SelectMany(l => Written().Matches(l)).Select(m => (Path.GetFileName(f), m.Groups[1].Value + (m.Value.EndsWith('+') ? "x" : string.Empty))))]; // "/cases/" + id

    private static IEnumerable<string> Manifests(string name) => Directory.GetFiles(RepositoryLayout.Src, name, SearchOption.AllDirectories).Where(Source);

    private static bool Source(string file) => !Path.GetRelativePath(RepositoryLayout.Src, file).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj");

    private static void Walk(JsonElement element, Action<JsonElement> visit)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            visit(element);
            foreach (var property in element.EnumerateObject())
            {
                Walk(property.Value, visit);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Walk(item, visit);
            }
        }
    }

    [GeneratedRegex(@"\{[^{}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex("""\$?"(/[^"]*)"(?: \+)?""", RegexOptions.CultureInvariant)]
    private static partial Regex Written();

    [GeneratedRegex(@"\bpath=""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex Route();

    [GeneratedRegex(@"useParams\(\)\['\*'\]|'\*': \w+", RegexOptions.CultureInvariant)]
    private static partial Regex RestRead();
}
