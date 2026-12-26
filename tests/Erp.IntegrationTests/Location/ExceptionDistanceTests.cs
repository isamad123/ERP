using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// The metres of a flagged punch belong to the location evidence and the employee's own words to the people of the review (slice S1.84a, R-2283, R-2284; R-614, R-973; FR-HRM-ATT-61, -72,
/// FR-KRN-IAM-13): the exception queue gives everybody else the band; the approval request leaves both values out for a reader who has no part in it.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExceptionDistanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Reason = "Client visit across the road S184a";
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "geo", services: LocationLogs.AddTo);
        await Licensed.WaitAsync(Ct);
        try
        {
            if (LicensedCodes.Add(_h.Code))
            {
                await LocationRig.LicenseAsync(fx, _h.Code);
            }
        }
        finally
        {
            Licensed.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task R614_FR_HRM_ATT_61_ATT_72_S184a_only_evidence_readers_see_the_metres_and_only_the_people_of_the_review_the_reason()
    {
        var r = await LocationRig.CreateAsync(_h);
        var punch = await r.PunchAsync("in", LocationRig.North(200m), reason: Reason);
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        var eventId = LocationRig.EventOf(punch);
        var exception = await _h.ScalarAsync<Guid>("select id from hrm.attendance_exceptions where event_id = $1", Ct, eventId);
        var metres = await _h.ScalarAsync<decimal>("select distance_m from hrm.attendance_exceptions where id = $1", Ct, exception);
        var band = await _h.ScalarAsync<string>("select distance_band from hrm.attendance_events where id = $1", Ct, eventId);
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.attendance_exceptions where id = $1", Ct, exception);
        var number = metres.ToString("0.##", CultureInfo.InvariantCulture);
        var (task, reviewer, _) = await r.TaskAsync(instance);
        Assert.NotEqual(Guid.Empty, reviewer);

        async Task<JsonElement> QueuedAsync(Guid user)
        {
            var queue = await _h.GetAsync(user, $"/api/hrm/attendance/exceptions?companyId={r.Org.Company}", Ct);
            Assert.True(queue.Status == HttpStatusCode.OK, queue.Body);
            return queue.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == exception);
        }

        // HR Admin reads the evidence: the metres. The line manager (the reviewer) and the auditor: the band.
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(metres, (await QueuedAsync(hr)).GetProperty("distanceM").GetDecimal());
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        foreach (var user in new[] { reviewer, auditor })
        {
            var row = await QueuedAsync(user);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("distanceM").ValueKind);
            Assert.Equal(band, row.GetProperty("distanceBand").GetString());
            var generated = await _h.GetAsync(user, $"/api/hrm/attendance-exceptions/{exception}", Ct);
            Assert.True(generated.Status == HttpStatusCode.OK, generated.Body);
            Assert.False(generated.Json.TryGetProperty("distanceM", out _), generated.Body); // hidden, not masked: masking would keep "00.1"
            Assert.DoesNotContain(Reason, generated.Body, StringComparison.Ordinal);
        }

        // The reviewer still decides with both values in front of them; the employee sees their own words.
        var shown = await _h.GetAsync(reviewer, $"/api/wf/tasks/{task}", Ct);
        Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
        Assert.Contains(Reason, shown.Body, StringComparison.Ordinal);
        Assert.Contains(number, shown.Body, StringComparison.Ordinal);
        var open = await _h.UserAsync(Ct); // a customer's role with the right to read requests and no field rules
        await _h.AssignAsync(open, await _h.RoleAsync(Ct, ["wf.workflow_instances.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Contains(Reason, (await _h.GetAsync(open, $"/api/wf/instances/{instance}", Ct)).Body, StringComparison.Ordinal);

        // The auditor sees the request and how it goes, without the reason and the metres; also in the generated read, which carries every value in one column.
        var request = await _h.GetAsync(auditor, $"/api/wf/instances/{instance}", Ct);
        Assert.True(request.Status == HttpStatusCode.OK, request.Body);
        var values = request.Json.GetProperty("request").GetProperty("values");
        Assert.False(values.TryGetProperty("reason", out _), request.Body);
        Assert.False(values.TryGetProperty("distance_m", out _), request.Body);
        Assert.Equal("outside_fence", values.GetProperty("kind").GetString());
        Assert.DoesNotContain(Reason, request.Body, StringComparison.Ordinal);
        var raw = await _h.GetAsync(auditor, $"/api/wf/workflow-instances/{instance}", Ct);
        Assert.True(raw.Status == HttpStatusCode.OK, raw.Body);
        Assert.False(raw.Json.TryGetProperty("context", out _), raw.Body);
    }
}
