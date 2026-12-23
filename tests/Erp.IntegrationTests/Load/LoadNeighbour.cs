using System.Diagnostics;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Load;

/// <summary>The neighbour's people at work (their own employee list, attendance dashboard, pay runs, HR dashboard, own profile), and the probes across customers.</summary>
internal sealed class LoadNeighbour(AccessHarness a, AccessHarness b, LoadWorld wa, LoadWorld wb)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int _probes;
    private int _crossed;

    private string[] Paths =>
    [
        "/api/hrm/employments?limit=50", $"/api/hrm/attendance/dashboard?companyId={wb.Company}", $"/api/hrm/pay-runs?companyId={wb.Company}",
        $"/api/hrm/hr-dashboard?companyId={wb.Company}", "/api/kernel/me",
    ];

    /// <summary>At least <paramref name="count"/> requests (in turn over the paths), with one probe across customers per round.</summary>
    public async Task<Timing> SampleAsync(int count)
    {
        var samples = new List<double>();
        for (var i = 0; samples.Count < count; i++)
        {
            samples.Add(await OneAsync(i));
            if (i % Paths.Length == 0)
            {
                await ProbeAsync();
            }
        }

        return Timing.Of(samples);
    }

    /// <summary>Requests one after another until <paramref name="load"/> ends.</summary>
    public async Task<(Timing Timing, int Probes, int Crossed)> WhileAsync(Task load)
    {
        var samples = new List<double>();
        _probes = 0;
        _crossed = 0;
        for (var i = 0; !load.IsCompleted || samples.Count < 20; i++)
        {
            samples.Add(await OneAsync(i));
            if (i % Paths.Length == 0)
            {
                await ProbeAsync();
            }
        }

        await load;
        return (Timing.Of(samples), _probes, _crossed);
    }

    private async Task<double> OneAsync(int i)
    {
        var path = Paths[i % Paths.Length];
        var t = Stopwatch.StartNew();
        var answer = await b.GetAsync(wb.Hr, path, Ct);
        var ms = t.Elapsed.TotalMilliseconds;
        Assert.True(answer.Status == HttpStatusCode.OK, $"{path}: {answer.Status} {answer.Body}");
        if (path.StartsWith("/api/hrm/employments", StringComparison.Ordinal))
        {
            Cross(wa.Templates.Concat(new[] { wa.Manager }).Any(id => answer.Body.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)));
        }

        return ms;
    }

    /// <summary>B asks on its own host for A's employee and A's payroll run; B's token is shown to A's host; A asks for B's employee. Only "not found" or "not signed in" is right.</summary>
    private async Task ProbeAsync()
    {
        Cross((await b.GetAsync(wb.Hr, $"/api/hrm/employments/{wa.Templates[0]}", Ct)).Status != HttpStatusCode.NotFound);
        Cross((await b.GetAsync(wb.Hr, $"/api/hrm/pay-runs/{wa.HistoryRun}/summary", Ct)).Status != HttpStatusCode.NotFound);
        Cross((await a.GetAsync(wa.Hr, $"/api/hrm/employments/{wb.Templates[0]}", Ct)).Status != HttpStatusCode.NotFound);
        using var client = TenancyFixture.Client(a.App, TenancyFixture.HostOf(a.Code), b.Token(wb.Hr));
        using var response = await client.GetAsync(new Uri($"/api/hrm/employments/{wa.Templates[0]}", UriKind.Relative), Ct);
        Cross(response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.Forbidden));
    }

    private void Cross(bool crossed)
    {
        _probes++;
        if (crossed)
        {
            _crossed++;
        }
    }
}
