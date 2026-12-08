using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// The five requirements that are properties of the whole build rather than of one feature:
/// FR-HRM-SSP-09, FR-HRM-SSP-14, NFR-20, NFR-21, NFR-22.
/// </summary>
public sealed partial class ClientAndDeploymentRuleTests
{
    private static string Root => RepositoryLayout.Root;

    private static IEnumerable<string> SourceFiles(string folder, string pattern) =>
        Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    // ---- FR-HRM-SSP-09: every client uses the same HRMIS services ----

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-09")]
    public void FR_HRM_SSP_09_the_portal_endpoints_only_delegate_to_the_shared_self_service_contracts()
    {
        var api = ProductAssemblies.Product.Single(p => p.Name == "Erp.Hrm.Api");
        var references = Assembly.LoadFrom(ProductAssemblies.PathOf(api)).GetReferencedAssemblies().Select(r => r.Name ?? string.Empty).ToList();

        // The HTTP layer has no database or business-implementation reference: whatever a client does, it goes through the contracts.
        Assert.DoesNotContain(references, r => r.StartsWith("Erp.Hrm.Infrastructure", StringComparison.Ordinal));
        Assert.DoesNotContain(references, r => r.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
        Assert.DoesNotContain(references, r => r.StartsWith("Npgsql", StringComparison.Ordinal));

        var me = File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Api/SelfService/MeEndpoints.cs"));
        var team = File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Api/SelfService/TeamEndpoints.cs"));
        Assert.Contains("IMeService", me, StringComparison.Ordinal);
        Assert.Contains("ITeamPortal", team, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-09")]
    public void FR_HRM_SSP_09_the_web_client_reaches_the_server_only_through_its_own_api_address()
    {
        var violations = new List<string>();
        foreach (var file in SourceFiles(Path.Combine(Root, "web/apps/web/src"), "*.ts*").Where(f => !f.Contains(".test.", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            if (AbsoluteAddress().IsMatch(text))
            {
                violations.Add(Path.GetRelativePath(Root, file));
            }
        }

        Assert.True(violations.Count == 0, "Web code names another host: " + string.Join(", ", violations));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-09")]
    public void FR_HRM_SSP_09_the_availability_of_a_function_per_client_comes_from_the_server_not_from_the_client()
    {
        var web = File.ReadAllText(Path.Combine(Root, "web/apps/web/src/modules/hrm/me-parts.tsx"));
        var server = File.ReadAllText(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Api/SelfService/TeamEndpoints.cs"));

        Assert.Contains("/api/hrm/me/functions", server, StringComparison.Ordinal);
        Assert.Contains("FunctionGate", web, StringComparison.Ordinal);
    }

    // ---- FR-HRM-SSP-14: self-service meets the accessibility, localization and performance rules ----

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-14")]
    public void FR_HRM_SSP_14_every_portal_text_exists_in_english_and_urdu()
    {
        foreach (var name in new[] { "portal", "manager", "workspace" })
        {
            var en = Keys(Path.Combine(Root, $"web/packages/i18n/messages/{name}.en.json"));
            var ur = Keys(Path.Combine(Root, $"web/packages/i18n/messages/{name}.ur.json"));

            Assert.NotEmpty(en);
            Assert.True(en.SetEquals(ur), $"{name}: texts missing in one language: {string.Join(", ", en.Except(ur).Concat(ur.Except(en)))}");
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-14")]
    public void FR_HRM_SSP_14_the_portal_screens_are_checked_for_accessibility_and_right_to_left_in_the_browser_suite()
    {
        foreach (var spec in new[] { "portal.spec.ts", "manager-portal.spec.ts" })
        {
            var text = File.ReadAllText(Path.Combine(Root, "web/apps/web/e2e", spec));
            Assert.Contains("accessible(", text, StringComparison.Ordinal);
        }

        // The sweep visits every menu screen, which includes the self-service ones, in Urdu at three widths.
        var sweep = File.ReadAllText(Path.Combine(Root, "web/apps/web/e2e/rtl-sweep.spec.ts"));
        Assert.Contains("360", sweep, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-14")]
    public void FR_HRM_SSP_14_portal_screens_are_lazy_loaded_and_the_build_enforces_the_size_budgets()
    {
        var build = File.ReadAllText(Path.Combine(Root, "web/package.json"));
        var budget = File.ReadAllText(Path.Combine(Root, "web/apps/web/scripts/budget.mjs"));
        var module = File.ReadAllText(Path.Combine(Root, "web/apps/web/src/modules/hrm.ts"));

        Assert.Contains("budget", build, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("process.exit", budget, StringComparison.Ordinal);
        Assert.DoesNotContain("from './hrm/me-", module, StringComparison.Ordinal);
    }

    // ---- NFR-20: the same build serves on-premises and SaaS ----

    [Fact]
    [Trait("Requirement", "NFR-20")]
    public void NFR_20_the_two_installation_profiles_differ_only_in_settings_never_in_the_build()
    {
        var onprem = SettingNames(Path.Combine(Root, "build/release/profiles/onprem.env.example"));
        var saas = SettingNames(Path.Combine(Root, "build/release/profiles/saas.env.example"));
        Assert.True(onprem.IsSubsetOf(saas), "On-premises setting not known to the SaaS profile: " + string.Join(", ", onprem.Except(saas)));

        var package = File.ReadAllText(Path.Combine(Root, "build/release/package.sh"));
        Assert.DoesNotContain("--profile", package, StringComparison.Ordinal);
        Assert.Contains("--profile", File.ReadAllText(Path.Combine(Root, "build/release/install.sh")), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "NFR-20")]
    public void NFR_20_no_product_code_branches_on_the_deployment_flavour()
    {
        var violations = SourceFiles(RepositoryLayout.Src, "*.cs")
            .Where(f => FlavourBranch().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(Root, f))
            .ToList();

        Assert.True(violations.Count == 0, "Code compares the deployment flavour: " + string.Join(", ", violations));
    }

    // ---- NFR-21: on-premises works without internet ----

    [Fact]
    [Trait("Requirement", "NFR-21")]
    public void NFR_21_product_code_names_no_outside_internet_address()
    {
        var violations = new List<string>();
        foreach (var file in SourceFiles(RepositoryLayout.Src, "*.cs"))
        {
            foreach (var line in File.ReadLines(file))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("///", StringComparison.Ordinal))
                {
                    continue;
                }

                var match = AbsoluteAddress().Match(line);
                if (match.Success && !Allowed(line))
                {
                    violations.Add($"{Path.GetRelativePath(Root, file)}: {match.Value}");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    [Trait("Requirement", "NFR-21")]
    public void NFR_21_the_web_application_fetches_nothing_from_another_host_and_notifications_have_an_in_app_fallback()
    {
        var hosting = File.ReadAllText(Path.Combine(Root, "src/Host/Erp.Host.Api/WebHosting.cs"));
        Assert.Contains("default-src 'self'", hosting, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self'", hosting, StringComparison.Ordinal);

        // In-app delivery needs no provider: the consumer that makes a notification never touches the mail transport,
        // and the web bell finds new ones by polling.
        var consumer = File.ReadAllText(Path.Combine(Root, "src/Platform/Erp.Kernel.Infrastructure/Notifications/NotificationConsumer.cs"));
        Assert.DoesNotContain("IEmailTransport", consumer, StringComparison.Ordinal);
        var bell = File.ReadAllText(Path.Combine(Root, "web/apps/web/src/shell/TopBar.tsx"));
        Assert.Contains("refetchInterval", bell, StringComparison.Ordinal);
    }

    // ---- NFR-22: tenant-specific endpoints, branding, policies and quotas; no per-customer code branches ----

    [Fact]
    [Trait("Requirement", "NFR-22")]
    public void NFR_22_no_product_code_branches_on_a_customer_name_or_host()
    {
        var violations = SourceFiles(RepositoryLayout.Src, "*.cs")
            .Where(f => !f.Contains("ControlPlane", StringComparison.Ordinal))
            .Where(f => CustomerBranch().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(Root, f))
            .ToList();

        Assert.True(violations.Count == 0, "Code compares a customer or tenant to a literal: " + string.Join(", ", violations));
    }

    [Fact]
    [Trait("Requirement", "NFR-22")]
    public void NFR_22_endpoints_branding_policies_and_quotas_are_data_the_product_already_has()
    {
        // The tenant comes from the host name (D-02), branding, entitlements and quotas are stored per customer.
        var kernel = SourceFiles(Path.Combine(Root, "src/Platform"), "*.cs").Select(File.ReadAllText).ToList();
        string[] expected = ["TenantResolution", "Branding", "entitlement-keys", "tenant_rate_per_minute"];
        foreach (var name in expected)
        {
            var found = kernel.Any(t => t.Contains(name, StringComparison.Ordinal))
                || SourceFiles(Path.Combine(Root, "src/Platform"), "*.json").Any(f => File.ReadAllText(f).Contains(name, StringComparison.Ordinal))
                || SourceFiles(Path.Combine(Root, "src/Platform"), "*.yaml").Any(f => File.ReadAllText(f).Contains(name, StringComparison.Ordinal));
            Assert.True(found, $"Expected a per-customer facility named {name}");
        }
    }

    // ---- guards that the rules above can fire ----

    [Fact]
    [Trait("Requirement", "NFR-22")]
    public void The_rules_detect_what_they_forbid()
    {
        Assert.Matches(CustomerBranch(), "if (tenant.Code == \"acme\") { }");
        Assert.Matches(FlavourBranch(), "if (profile == \"saas\") { }");
        Assert.Matches(AbsoluteAddress(), "var u = \"https://api.vendor.com/x\";");
        Assert.DoesNotMatch(CustomerBranch(), "if (tenant.Code == requested.Code) { }");
        Assert.True(Allowed("var ns = \"http://schemas.microsoft.com/x\";"));
        Assert.False(Allowed("var u = \"https://api.vendor.com/x\";"));
    }

    private static bool Allowed(string address) =>
        address.Contains("localhost", StringComparison.OrdinalIgnoreCase)
        || address.Contains("127.0.0.1", StringComparison.Ordinal)
        || address.Contains("example.", StringComparison.OrdinalIgnoreCase)
        || address.Contains("w3.org", StringComparison.OrdinalIgnoreCase)
        || address.Contains("schemas.", StringComparison.OrdinalIgnoreCase)
        || address.Contains("openxmlformats", StringComparison.OrdinalIgnoreCase)
        || address.Contains("xmlns", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Keys(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
    }

    private static HashSet<string> SettingNames(string file) =>
        File.ReadAllLines(file)
            .Select(l => SettingLine().Match(l))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex("""["'`]https?://[A-Za-z0-9]""")]
    private static partial Regex AbsoluteAddress();

    [GeneratedRegex("""^([A-Z][A-Z0-9_]+)=""")]
    private static partial Regex SettingLine();

    [GeneratedRegex("""(==|!=|Equals\()\s*"(saas|onprem|on-prem|on_prem|on-premises)"|"(saas|onprem|on-prem|on_prem)"\s*(==|!=)""", RegexOptions.IgnoreCase)]
    private static partial Regex FlavourBranch();

    [GeneratedRegex("""\b(tenant|customer)[A-Za-z]*\.(Code|Name|Slug|Host|HostName)\s*(==|!=)\s*"|"[a-z0-9-]+"\s*(==|!=)\s*(tenant|customer)[A-Za-z]*\.(Code|Name|Slug|Host|HostName)""", RegexOptions.IgnoreCase)]
    private static partial Regex CustomerBranch();
}
