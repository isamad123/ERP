using System.Net;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>What people do about mistakes of closed months (gap part G7).</summary>
internal sealed partial class YearSimulation
{
    private void PlanCorrections(Story s)
    {
        if (!s.Clock)
        {
            return;
        }

        foreach (var back in YearScript.GivenBack.Where(b => y.Script.Months.Contains(b.Month)))
        {
            On(back.On, $"{s.Key}: a late day of {YearScript.Name(back.Month)} is {(back.Waived ? "waived" : "corrected")}", () => LateBackAsync(s, back));
        }
    }

    private async Task LateBackAsync(Story s, LateBack back)
    {
        var day = YearScript.ClockMonth(back.Month).Late[back.LateDay];
        y.Tick();
        var asked = back.Waived
            ? await y.PostAsync(Of(s).User, $"/api/hrm/attendance/penalties/{await y.Harness.ScalarAsync<Guid>("select id from hrm.attendance_penalties where employment_id = $1 and work_date = $2 and status = 'applied'", Ct, Of(s).Employment, day)}/waiver",
                new { reason = "TEST flood on the road" }, Ct)
            : await y.PostAsync(y.Hr, "/api/hrm/attendance/adjustments", new
            {
                employmentId = Of(s).Employment, kind = "attendance", reason = "TEST the reader was wrong", days = new[] { new { date = Iso(day), result = "present", lateMinutes = 0 } },
            }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await y.ApproveAsync(asked.Json.GetProperty("id").GetGuid());
        await y.DispatchAsync();
    }
}
