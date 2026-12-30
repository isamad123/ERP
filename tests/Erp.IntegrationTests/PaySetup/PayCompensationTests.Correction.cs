using System.Net;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.PaySetup;

/// <summary>The salary in force corrected from its first day (G7, B90, R-3768; FR-HRM-PAY-06, FR-XM-05, FR-XM-32). The difference of months already paid: the people RETYPED of the year simulation (<c>YearCycle/YearScript.Corrections.cs</c>) and <c>RetroUnitTests</c>.</summary>
public sealed partial class PayCompensationTests
{
    private Task<Answer> SalaryAsync(Rig rig, Guid employment, Guid structure, Guid basic, DateOnly from, decimal amount, bool? correction = null, string reasonCode = "increment") =>
        _h.PostAsync(rig.Admin, $"{Employments}/{employment}/compensation", new
        {
            structureId = structure, validFrom = Iso(from), reasonCode, correction, reason = "typed wrong", lines = new object[] { new { componentId = basic, amount } },
        }, Ct);

    private async Task ApproveAsync(Rig rig, Answer held)
    {
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(rig.Admin, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(rig.Second, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_06_FR_XM_05_FR_XM_32_the_salary_in_force_is_corrected_from_its_first_day_always_by_two_people_and_the_wrong_one_stays_in_the_history()
    {
        var rig = await RigAsync(approval: false); // the setting that asks for a second person is off: a correction asks for one all the same
        var from = Today.AddDays(-200);
        var s = await BasicStructureAsync(rig, from.AddDays(-60));
        var employment = await HireAsync(rig);

        var nothing = await SalaryAsync(rig, employment, s.Structure, s.Basic, from, 50_000m, correction: true, "correction");
        Assert.Equal("errors.hrm.pay.compensation_nothing_to_correct", nothing.Text("title"));
        Assert.Equal(HttpStatusCode.Created, (await SalaryAsync(rig, employment, s.Structure, s.Basic, from, 500_000m, reasonCode: "initial_pay")).Status);

        // The first salary, typed with a nought too many: from the same day, and it may also begin earlier (never before joining).
        var held = await SalaryAsync(rig, employment, s.Structure, s.Basic, from.AddDays(-30), 50_000m, correction: true, "correction");
        var shown = await _h.GetAsync(rig.Second, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains("hrm.pay.change.detail.correction", shown.Body, StringComparison.Ordinal);
        Assert.Equal(500_000m, await AmountOnAsync(employment, s.Basic, from)); // nothing before the second person
        await ApproveAsync(rig, held);
        Assert.Equal(50_000m, await AmountOnAsync(employment, s.Basic, from.AddDays(-30)));
        Assert.Equal(50_000m, await AmountOnAsync(employment, s.Basic, from));

        // The wrong one is in force on no day, stays readable with its amount, and the page marks it.
        Assert.Equal($"{Iso(from)}|{Iso(from)}|500000.0000", await _h.ScalarAsync<string>(
            "select a.valid_from || '|' || a.valid_to || '|' || l.amount from hrm.compensation_assignments a join hrm.compensation_lines l on l.assignment_id = a.id where a.employment_id = $1 and a.valid_to = a.valid_from", Ct, employment));
        var read = await _h.GetAsync(rig.Admin, $"{Employments}/{employment}/compensation", Ct);
        Web.WebAnswers.Same("salary-corrected", read.Json, "reasonCode", "replaced", "current", "kind", "mayChange");
        Assert.Equal([(50_000m, false), (500_000m, true)], read.Json.GetProperty("history").EnumerateArray()
            .Select(x => (x.GetProperty("lines")[0].GetProperty("amount").GetDecimal(), x.GetProperty("replaced").GetBoolean())).OrderBy(x => x.Item1));
        Assert.Equal(50_000m, read.Json.GetProperty("current").GetProperty("lines")[0].GetProperty("amount").GetDecimal());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.compensation.changed' and aggregate_id = $1", Ct, employment)); // payroll works the paid months out again

        // A raise from a later day; then that raise is corrected on its own first day only: the salary before it has ended and keeps its days.
        var raise = from.AddDays(60);
        Assert.Equal(HttpStatusCode.Created, (await SalaryAsync(rig, employment, s.Structure, s.Basic, raise, 60_000m)).Status);
        foreach (var day in new[] { raise.AddDays(-1), raise.AddDays(1), from })
        {
            var refused = await SalaryAsync(rig, employment, s.Structure, s.Basic, day, 65_000m, correction: true, "correction");
            Assert.Equal("errors.hrm.pay.compensation_correction_day", FieldError(refused, "validFrom"));
        }

        await ApproveAsync(rig, await SalaryAsync(rig, employment, s.Structure, s.Basic, raise, 65_000m, correction: true, "correction"));
        Assert.Equal(50_000m, await AmountOnAsync(employment, s.Basic, raise.AddDays(-1)));
        Assert.Equal(65_000m, await AmountOnAsync(employment, s.Basic, raise));

        // Without the word it is a new salary as before: from a later day only.
        var plain = await SalaryAsync(rig, employment, s.Structure, s.Basic, raise, 70_000m);
        Assert.Equal("errors.hrm.pay.compensation_not_later", FieldError(plain, "validFrom"));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1 and valid_to is null", Ct, employment));

        // Two of one day corrected again: still exactly one in force on every day.
        await ApproveAsync(rig, await SalaryAsync(rig, employment, s.Structure, s.Basic, raise, 66_000m, correction: true, "correction"));
        Assert.Equal(66_000m, await AmountOnAsync(employment, s.Basic, raise));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1 and valid_from = $2 and valid_to = valid_from", Ct, employment, raise));
    }

    private Task<decimal> AmountOnAsync(Guid employment, Guid component, DateOnly day) => _h.ScalarAsync<decimal>("""
        select l.amount from hrm.compensation_assignments a join hrm.compensation_lines l on l.assignment_id = a.id
        where a.employment_id = $1 and l.component_id = $2 and a.valid_from <= $3 and (a.valid_to is null or a.valid_to > $3)
        """, Ct, employment, component, day);

    [Fact]
    public async Task G7_FR_HRM_PAY_06_FR_XM_32_a_correction_that_became_stale_while_it_waited_and_one_before_joining_are_not_applied()
    {
        var rig = await RigAsync(approval: false);
        var from = Today.AddDays(-100);
        var s = await BasicStructureAsync(rig, from.AddDays(-390));
        var employment = await HireAsync(rig);
        Assert.Equal(HttpStatusCode.Created, (await SalaryAsync(rig, employment, s.Structure, s.Basic, from, 10_000m, reasonCode: "initial_pay")).Status);
        var early = await SalaryAsync(rig, employment, s.Structure, s.Basic, Today.AddDays(-401), 11_000m, correction: true, "correction");
        Assert.Equal("errors.hrm.pay.compensation_before_joining", FieldError(early, "validFrom"));

        // A raise recorded while the correction of the first salary waits: the correction no longer names the newest salary.
        var held = await SalaryAsync(rig, employment, s.Structure, s.Basic, from, 11_000m, correction: true, "correction");
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.Created, (await SalaryAsync(rig, employment, s.Structure, s.Basic, from.AddDays(20), 12_000m)).Status);
        var approved = await _h.PostAsync(rig.Second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, approved.Status);
        Assert.Contains("errors.hrm.pay.compensation_correction_day", approved.Body, StringComparison.Ordinal);
        Assert.Equal(10_000m, await AmountOnAsync(employment, s.Basic, from));
    }

    [Fact]
    public async Task G7_review_point_R_3819_FR_XM_32_salary_changes()
    {
        var rig = await RigAsync(approval: true);
        var from = Today.AddDays(-100);
        var s = await BasicStructureAsync(rig, from.AddDays(-60));
        var (employment, other) = (await HireAsync(rig), await HireAsync(rig));
        await _h.ExecAsync("update hrm.employments set person_id = (select person_id from hrm.employments where id = $1), is_primary = false where id = $2", Ct, employment, other);

        foreach (var user in new[] { rig.Admin, rig.Second })
        {
            await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, other);
            var own = await SalaryAsync(rig, employment, s.Structure, s.Basic, from, 50_000m, reasonCode: "initial_pay");
            if (user == rig.Admin)
            {
                Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.pay.compensation_own"), (own.Status, own.Text("title")));
                Assert.False((await _h.GetAsync(rig.Admin, $"{Employments}/{employment}/compensation", Ct)).Json.GetProperty("mayChange").GetBoolean());
                continue;
            }

            Assert.True(own.Status == HttpStatusCode.Accepted, own.Body);
            var decided = await _h.PostAsync(rig.Second, $"/api/iam/maker-checker-requests/{own.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "mine" }, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, decided.Status);
            Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1", Ct, employment));
        }
    }
}
