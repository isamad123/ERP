using System.Net;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// S1.84b (R-2288; FR-KRN-IAM-12): a right to do something counts for the records of the role that gives it. It never joins the reading scope of another role: an auditor for all
/// companies who is also an employee submits claims for themselves only.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ActingRightTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task R2288_FR_HRM_CMP_05_an_employee_who_is_also_auditor_submits_no_benefit_claim_for_somebody_else()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (someone, _) = await org.HireAsync();
        var (auditor, auditorUser) = await org.HireAsync("auditor");
        await _h.AssignAsync(auditorUser, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        foreach (var (employment, expected) in new[] { (someone, HttpStatusCode.NotFound), (auditor, HttpStatusCode.Created) })
        {
            var enrolment = (await _h.RowAsync("hrm.benefit_enrollments", org.Company, new Dictionary<string, object?>
            {
                ["employment_id"] = employment, ["valid_from"] = _h.Today.AddDays(-30), ["valid_to"] = null, ["status"] = "active",
            }, Ct))["id"];
            var answer = await _h.PostAsync(auditorUser, "/api/hrm/comp/benefit-claims", new { enrollmentId = enrolment, claimDate = _h.Today.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), amountClaimed = 100m }, Ct);
            Assert.True(answer.Status == expected, $"{answer.Status} {answer.Body}");
        }
    }
}
