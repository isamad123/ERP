using System.Net;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>What people do in the stories of the second part (slice S1.83c): trips, card statements, exchange rates and the move to the second company.</summary>
internal sealed partial class YearSimulation
{
    private readonly Dictionary<string, Guid> _trips = new(StringComparer.Ordinal);

    private static IEnumerable<decimal> LinesOf(Claim claim) => claim.Card is not { } card ? [claim.Amount] : new[] { claim.Amount - card.Amount, card.Amount }.Where(a => a != 0m);

    private void PlanPartTwo(Story s)
    {
        foreach (var trip in s.Trips)
        {
            On(trip.AskedOn, $"{s.Key} asks for the {trip.Name} trip with an advance of {trip.Asked:0}", () => TripAsync(s, trip));
            On(trip.PaidOn, $"payroll pays {s.Key} an advance of {trip.Allowed:0.00}", () => AdvanceAsync(s, trip, "paid", trip.Allowed, trip.PaidOn));
            if (trip.Returned is { } back)
            {
                On(back.On, $"{s.Key} gives back {back.Amount:0.00}", () => AdvanceAsync(s, trip, "returned", back.Amount, back.On));
            }
        }

        foreach (var claim in s.Claims.Where(c => c.Card is not null))
        {
            On(claim.Card!.StatementOn, $"a card statement with {claim.Card.Amount:0.00} of {s.Key} is entered", () => StatementAsync(s, claim));
            if (claim.Card.UndoneOn is { } undone)
            {
                On(undone, $"the match of {s.Key}'s card purchase is undone", () => UndoAsync(s, claim));
            }
        }

        foreach (var early in s.Early)
        {
            On(early.On, $"{early.SharePercent:0} percent of {s.Key}'s salary of {YearScript.Name(early.Month)} is paid early", () => EarlyAsync(s, early));
        }

        if (s.Abroad)
        {
            foreach (var month in y.Script.Months)
            {
                if (month == YearScript.RateCorrectedIn)
                {
                    On(YearScript.MonthEnd(month).AddDays(-1), "a wrong exchange rate is entered", () => y.RateAsync(month, YearScript.RateOf(month) + 1m, "TEST read from the wrong line"));
                }

                On(YearScript.MonthEnd(month), "the month's exchange rate is entered", () => y.RateAsync(month, YearScript.RateOf(month), "TEST month end"));
            }
        }

        if (s.Leaves is { ToSecondCompany: true } leaves && second is not null)
        {
            var on = leaves.LastDay.AddDays(1);
            On(leaves.HandedIn, $"{s.Key}'s move to the second company is recorded", () => y.SendAsync(s, on, second.Company));

            // The first night in the order of the product's own schedule: the move takes effect at 00:20, the month's leave is earned at 01:30 (planned below, after this).
            On(on, $"{s.Key} moves to the second company", async () =>
            {
                await y.JobAsync("hrm.employment_events_due", new { }, ofCompany: false);
                await y.DispatchAsync();
            });
            var there = second.Company.Script.People.Single(p => p.Key == s.Key);
            second.On(on, $"{s.Key} starts in the second company", () => second.Company.ReceiveAsync(there, y));
            second.On(on.AddDays(8), $"the first company's income and tax of {s.Key} are entered", () => second.Company.EarlierEmployerAsync(there));
        }
    }

    private YearCompany Company => y;

    private async Task TripAsync(Story s, Trip trip)
    {
        var asked = await y.PostAsync(Of(s).User, "/api/hrm/travel-requests", new
        {
            purpose = "TEST visit", startDate = Iso(trip.First), endDate = Iso(trip.Last), estimatedCost = trip.Asked, advanceRequested = trip.Asked, submit = true,
            legs = new[] { new { fromPlace = "TEST A", toPlace = "TEST B", travelOn = Iso(trip.First), mode = "air" } },
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        _trips[$"{s.Key}/{trip.Name}"] = id;
        if (trip.Allowed != trip.Asked)
        {
            var allowed = await y.PostAsync(y.LineManager, $"/api/hrm/travel-requests/{id}/advance-decision", new { amount = trip.Allowed }, Ct);
            Assert.True(allowed.Status == HttpStatusCode.OK, allowed.Body);
        }

        await y.ApproveAsync(id);
        Assert.Equal("approved", await y.Harness.ScalarAsync<string>("select status from hrm.travel_requests where id = $1", Ct, id));
    }

    private async Task AdvanceAsync(Story s, Trip trip, string kind, decimal amount, DateOnly on)
    {
        var entered = await y.PostAsync(y.Asker, $"/api/hrm/travel-requests/{_trips[$"{s.Key}/{trip.Name}"]}/advance-entries", new { kind, amount, date = Iso(on), reference = "TEST-" + trip.Name }, Ct);
        Assert.True(entered.Status == HttpStatusCode.OK, entered.Body);
    }

    private async Task StatementAsync(Story s, Claim claim)
    {
        var card = claim.Card!;
        var entered = await y.PostAsync(y.Hr, "/api/hrm/card-statements", new
        {
            companyId = y.Company, statementRef = "TEST-" + Iso(card.StatementOn), currencyCode = y.Currency, paidBy = card.CompanyPays ? "company" : "employee",
            lines = new[] { new { date = Iso(claim.MadeOn), amount = card.Amount, employeeNo = await y.Harness.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, Of(s).Employment) } },
        }, Ct);
        Assert.True(entered.Status == HttpStatusCode.Created, entered.Body);
    }

    private async Task UndoAsync(Story s, Claim claim)
    {
        var line = await y.Harness.ScalarAsync<Guid>("select id from hrm.card_statement_lines where employment_id = $1 and txn_date = $2 and amount = $3", Ct, Of(s).Employment, claim.MadeOn, claim.Card!.Amount);
        var undone = await y.PostAsync(y.Hr, $"/api/hrm/card-statement-lines/{line}/unmatch", null, Ct);
        Assert.True(undone.Status == HttpStatusCode.OK, undone.Body);
    }
}
