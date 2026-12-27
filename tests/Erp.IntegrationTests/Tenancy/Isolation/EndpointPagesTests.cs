namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The server's half of the check that no function stays without a page unnoticed (slice S1.98, CR-224, R-2308): the host's own endpoints as a list the reader of the web and
/// phone sources compares with (<c>build/endpoint-pages.mjs</c>, runbook <c>docs/runbooks/endpoint-pages.md</c>). With <c>ERP_ENDPOINTS_OUT</c> it writes the list to that file.
/// </summary>
public sealed class EndpointPagesTests
{
    [Fact]
    public void R_2308_S198_the_list_of_endpoints_for_the_page_check_holds_every_endpoint_once()
    {
        // A generated read is marked, because a hand-written page may stand in for it; nothing else of the endpoint matters to the check.
        var lines = EndpointInventory.All.Select(e => e.Key + (e.Generated ? " generated" : string.Empty)).ToList();
        Assert.True(lines.Count > 1_900, $"only {lines.Count} endpoints were found");
        Assert.Equal(lines.Count, lines.Distinct(StringComparer.Ordinal).Count());
        Assert.All(lines, l => Assert.Matches("^(GET|POST|PUT|PATCH|DELETE|\\*) /[^ ]*( generated)?$", l));
        if (Environment.GetEnvironmentVariable("ERP_ENDPOINTS_OUT") is { Length: > 0 } file)
        {
            File.WriteAllLines(file, lines);
        }
    }
}
