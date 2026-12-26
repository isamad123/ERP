using System.Net;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>The actions of an early salary (CR-201, pull request #392; R-2377): not carried out until the story is in the script.</summary>
internal sealed partial class YearSimulation
{
    private async Task EarlyAsync(Story s, EarlyPay early)
    {
        if (!_earlyAllowed)
        {
            // Off by default for every pay group; switched on by two people.
            y.Tick();
            var asked = await y.Harness.PutAsync(y.Asker, $"/api/hrm/pay-groups/{y.Pay.Group}", new { earlyReleaseEnabled = true, rowVersion = await y.Harness.ScalarAsync<long>("select row_version from hrm.pay_groups where id = $1", Ct, y.Pay.Group) }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var agreed = await y.PostAsync(y.Checker, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("earlyReleaseChange").GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
            Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
            _earlyAllowed = true;
        }

        await FinishAsync(await MakeAsync(early.Month, Runs.Early, new
        {
            kind = "early_salary", employmentIds = new[] { Of(s).Employment },
            earlySalary = new { releaseDate = Iso(early.On), sharePercent = early.SharePercent, reason = "TEST holiday", paymentComponentId = y.Components[Parts.EarlyPaid].Id, recoveryComponentId = y.Components[Parts.EarlyTaken].Id },
        }));
    }
}
