using Erp.IntegrationTests.Mobile;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The server's half of the check that no function stays without a page unnoticed (slice S1.98, CR-224, R-2308): the host's own endpoints as a list the reader of the web and
/// phone sources compares with (<c>build/endpoint-pages.mjs</c>, runbook <c>docs/runbooks/endpoint-pages.md</c>). With <c>ERP_ENDPOINTS_OUT</c> it writes the list to that file.
/// </summary>
public sealed class EndpointPagesTests
{
    private static readonly string[] Folders = ["src/Platform/Erp.Kernel.Infrastructure/Access", "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access"];

    /// <summary>The permission an endpoint names; none for one that asks for no permission or decides in its service (written as a word without a dot, for example "-").</summary>
    private static string? Right(ApiEndpoint e) => e.Permission is { } p && p.Contains('.', StringComparison.Ordinal) ? p : null;

    [Fact]
    public void R_2308_S198_the_list_of_endpoints_for_the_page_check_holds_every_endpoint_once()
    {
        // A generated read is marked, because a hand-written page may stand in for it; nothing else of the endpoint matters to the check.
        var lines = EndpointInventory.All.Select(e => e.Key + (e.Generated ? " generated" : string.Empty) + (Right(e) is { } right ? " permission=" + right : string.Empty)).ToList();
        Assert.True(lines.Count > 1_900, $"only {lines.Count} endpoints were found");
        Assert.Equal(lines.Count, lines.Distinct(StringComparer.Ordinal).Count());
        Assert.All(lines, l => Assert.Matches("^(GET|POST|PUT|PATCH|DELETE|\\*) /[^ ]*( generated)?( permission=[a-z0-9_.]+)?$", l));
        if (Environment.GetEnvironmentVariable("ERP_ENDPOINTS_OUT") is { Length: > 0 } file)
        {
            File.WriteAllLines(file, lines);
        }
    }

    /// <summary>
    /// The server's half of the check that every shipped role can do what its pages ask (R-3254, CR-231): what each shipped role holds once <c>migrate</c> or provisioning has
    /// seeded it, one "role permission" a line. With <c>ERP_ROLES_OUT</c> it writes the list for <c>build/role-pages.mjs</c>.
    /// </summary>
    [Trait("Requirement", "FR-HRM-ROL-01")]
    [Fact]
    public void FR_HRM_ROL_01_R3254_the_list_of_what_each_shipped_role_holds_is_complete()
    {
        var manifests = Folders.Select(f => AccessManifest.Load(Path.Combine(ContractNode.RepositoryRoot(), f))).ToList();
        var codes = AccessSetup.HandWritten.Concat(manifests.SelectMany(m => m.Permissions)).Select(p => p.Code).Distinct(StringComparer.Ordinal).ToList();
        var lines = manifests.SelectMany(m => m.Roles).GroupBy(r => r.Code, StringComparer.Ordinal).SelectMany(role =>
        {
            var except = role.SelectMany(r => r.Except ?? []).SelectMany(p => AccessSetup.Matching(p, codes)).ToHashSet(StringComparer.Ordinal);
            return role.SelectMany(r => r.Permissions).SelectMany(p => AccessSetup.Matching(p, codes)).Where(p => !except.Contains(p)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(p => $"{role.Key} {p}");
        }).ToList();
        Assert.All(manifests.SelectMany(m => m.Roles).Where(r => r.Code is not ("tenant_admin" or "attendance_screen")).Select(r => r.Code).Distinct(StringComparer.Ordinal), role => Assert.Contains($"{role} iam.self.manage", lines));

        // Every permission an endpoint names is a registered one: else the comparison would call every role short of it.
        var unknown = EndpointInventory.All.Where(e => e.PlatformKind is null && Right(e) is { } right && !codes.Contains(right)).Select(e => $"{e.Key}: {e.Permission}").ToList();
        Assert.True(unknown.Count == 0, string.Join('\n', unknown));
        if (Environment.GetEnvironmentVariable("ERP_ROLES_OUT") is { Length: > 0 } file)
        {
            File.WriteAllLines(file, lines);
        }
    }
}
