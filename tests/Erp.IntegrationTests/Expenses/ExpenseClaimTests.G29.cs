using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Expenses;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Expenses;

/// <summary>Part G29 (lines B133, B134 and B135; R-3936, R-3937, R-3939): the rest of an advance is written off by two people, one receipt in two claims is said, and a list says whose claim it is.</summary>
public sealed partial class ExpenseClaimTests
{
    private Task<Identity.Answer> WriteOffAsync(Guid user, Guid trip, string? reason) => _h.PostAsync(user, $"/api/hrm/travel-requests/{trip}/advance-write-off", new { reason }, Ct);

    private Task<Identity.Answer> DecideAsync(Guid user, Identity.Answer asked, string how = "approve") =>
        _h.PostAsync(user, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/{how}", new { reason = "agreed" }, Ct);

    [Fact]
    [Trait("Requirement", "FR-HRM-EXP-04")]
    [Trait("Requirement", "FR-XM-32")]
    [Trait("Requirement", "FR-XM-05")]
    public async Task G29_B133_FR_HRM_EXP_04_FR_XM_32_what_is_left_of_an_advance_is_written_off_with_a_reason_and_a_second_person_and_the_trip_closes()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o);
        var trip = await TripAsync(o, user!.Value, 1_000m);
        Assert.Equal(HttpStatusCode.Conflict, (await WriteOffAsync(o.Finance, trip, "Nothing paid yet")).Status);
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "paid", 1_000m)).Status);
        _h.Clock.Advance(TimeSpan.FromSeconds(1)); // two entries of one day stand in the order they were made
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "returned", 987.5m)).Status);
        const string Why = "Twelve and a half lost in the exchange office";

        // Who may ask: finance, with a reason; not the traveller, not HR, not the manager.
        Assert.Equal(HttpStatusCode.BadRequest, (await WriteOffAsync(o.Finance, trip, "  ")).Status);
        foreach (var nobody in new[] { user.Value, await _h.UserAsync(Ct, null, "line_manager"), o.Approver })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await WriteOffAsync(nobody, trip, Why)).Status);
        }

        var asked = await WriteOffAsync(o.Finance, trip, Why);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(12.5m, await OpenAsync(trip)); // nothing is written before the second person
        Assert.Contains("write_off_waiting", (await WriteOffAsync(o.Finance, trip, Why)).Body, StringComparison.Ordinal);
        var page = await _h.GetAsync(o.Finance, $"/api/hrm/travel-requests/{trip}/details", Ct);
        Assert.True(page.Json.GetProperty("writeOffWaiting").GetBoolean());
        WebAnswers.Same("trip-write-off-waiting", page.Json, "status", "kind", "mode");

        // Who decides: another payroll manager, who sees amount and reason; never whoever asked, nor the traveller though they are payroll managers.
        var second = await _h.UserAsync(Ct, null, "payroll_manager");
        var card = (await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == asked.Json.GetProperty("requestId").GetGuid());
        Assert.Contains("12.5 " + o.Currency, card.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(Why, card.GetRawText(), StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await DecideAsync(o.Finance, asked)).Status);
        var traveller = await _h.UserAsync(Ct, null, "payroll_manager");
        await _h.ExecAsync("insert into hrm.employments select (jsonb_populate_record(e, jsonb_build_object('id', gen_random_uuid(), 'user_ref', $2::uuid, 'employee_no', 'G29-' || left($1::text, 13), 'is_primary', false))).* from hrm.employments e where e.id = $1", Ct, employment, traveller);
        Assert.Contains("own_request", (await DecideAsync(traveller, asked)).Body, StringComparison.Ordinal); // the same person, through another employment

        // The rest changed in between: what was asked for is void and is asked for again.
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "returned", 2.5m)).Status);
        Assert.Contains("errors.hrm.travel.rest_changed", (await DecideAsync(second, asked)).Body, StringComparison.Ordinal);
        Assert.Equal(10m, await OpenAsync(trip));
        await DecideAsync(second, asked, "reject");
        var again = await WriteOffAsync(o.Finance, trip, Why);
        Assert.True(again.Status == HttpStatusCode.Accepted, again.Body);
        var done = await DecideAsync(second, again);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(0m, await OpenAsync(trip));
        Assert.Equal(("written_off", 10m, Why), await _h.ScalarAsync<string>("select kind || '|' || amount::numeric(9,1) || '|' || reference from hrm.travel_advance_entries where request_id = $1 and kind = 'written_off'", Ct, trip) is { } line
            ? (line.Split('|')[0], decimal.Parse(line.Split('|')[1], System.Globalization.CultureInfo.InvariantCulture), line.Split('|')[2]) : default);

        // The journal learns the loss; the words of a person stay in the ledger. Nothing more is paid on the trip, and it closes.
        var told = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.travel_advance.recorded' and aggregate_id = $1 and payload->>'kind' = 'written_off'", Ct, trip);
        Assert.DoesNotContain("exchange office", told, StringComparison.Ordinal);
        Assert.Contains(again.Json.GetProperty("requestId").GetGuid().ToString(), told, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await EntryAsync(o.Finance, trip, "paid", 1m)).Status);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.travel_advance_entries set reference = 'x' where request_id = $1", Ct, trip)); // append-only
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Finance, $"/api/hrm/travel-requests/{trip}/close", null, Ct)).Status);
    }

    /// <summary>"Whoever made the trip or travels" is the person (X4, R-3892): not by an account of another employment of theirs either.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "FR-HRM-EMP-13")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G29_B133_FR_XM_32_X4_the_traveller_and_whoever_made_the_trip_neither_ask_for_the_write_off_nor_decide_it_by_another_account(bool maker)
    {
        var o = await OrgAsync();
        var (traveller, user) = await HireAsync(o);
        var trip = await TripAsync(o, user!.Value, 100m);
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(o.Finance, trip, "paid", 100m)).Status);
        var person = traveller;
        if (maker)
        {
            (person, var colleague) = await HireAsync(o);
            await _h.ExecAsync("update hrm.travel_requests set created_by = $2, row_version = row_version + 1 where id = $1", Ct, trip, colleague!.Value);
        }

        var other = await _h.UserAsync(Ct, null, "payroll_manager");
        await _h.LinkSecondAsync(person, other, Ct);
        Assert.Contains("own_request", (await WriteOffAsync(other, trip, "The rest is lost")).Body, StringComparison.Ordinal);
        var asked = await WriteOffAsync(o.Finance, trip, "The rest is lost");
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Contains("own_request", (await DecideAsync(other, asked)).Body, StringComparison.Ordinal);
        Assert.Equal(100m, await OpenAsync(trip));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(await _h.UserAsync(Ct, null, "payroll_manager"), asked)).Status);
        Assert.Equal(0m, await OpenAsync(trip));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EXP-03")]
    public async Task G29_B134_FR_HRM_EXP_03_one_receipt_in_two_claims_or_on_two_lines_is_said_to_the_approver_and_never_stops_a_claim()
    {
        var o = await OrgAsync();
        var (_, user) = await HireAsync(o);
        var strict = await CategoryAsync(o, Code("ST"), blocks: true); // a category that refuses flagged lines
        var day = Today.AddDays(-3);
        async Task<Guid> WithReceiptAsync(params (decimal Amount, DateOnly Day)[] lines)
        {
            var draft = await ClaimAsync(user!.Value, [.. lines.Select(l => Line(strict, l.Day, l.Amount, o.Currency))]);
            var id = draft.Json.GetProperty("id").GetGuid();
            var file = await ReceiptAsync(user.Value, id, "hotel-bill-g29");
            var ids = draft.Json.GetProperty("lines").EnumerateArray().ToDictionary(l => (l.GetProperty("amount").GetDecimal(), l.GetProperty("expenseDate").GetString()), l => l.GetProperty("id").GetGuid());
            var saved = await _h.PutAsync(user.Value, $"{Claims}/{id}", new { reimburseVia = "payroll", rowVersion = draft.Json.GetProperty("rowVersion").GetInt64(), lines = lines.Select(l => Line(strict, l.Day, l.Amount, o.Currency, receipt: file, id: ids[(l.Amount, Iso(l.Day))])).ToArray() }, Ct);
            Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
            return id;
        }

        async Task<Identity.Answer> SendAsync(Guid id) => await _h.PostAsync(user!.Value, $"{Claims}/{id}/submit", new { }, Ct);

        // One bill over two lines of one claim: said on both, sent all the same.
        var split = await WithReceiptAsync((60m, day), (40m, day));
        var sent = await SendAsync(split);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var seen = await DetailAsync(o.Approver, split);
        Assert.All(seen.GetProperty("lines").EnumerateArray(), l => Assert.Equal([ExpenseFlags.ReceiptSplit], Flags(l)));

        // The same bill once more in another claim, with another amount: the approver is told, and in which claim.
        var later = await WithReceiptAsync((75m, day.AddDays(1)));
        sent = await SendAsync(later);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var number = seen.GetProperty("claimNo").GetString();
        var line = Assert.Single((await DetailAsync(o.Approver, later)).GetProperty("lines").EnumerateArray());
        Assert.Equal([ExpenseFlags.ReceiptReused], Flags(line));
        Assert.Equal([number], line.GetProperty("receiptAlsoIn").EnumerateArray().Select(n => n.GetString()));
        Assert.False(line.GetProperty("blocksSubmit").GetBoolean());
        WebAnswers.Same("claim-receipt-reused", await DetailAsync(o.Approver, later), "status", "flags");
        Assert.Equal(JsonValueKind.Null, Assert.Single((await DetailAsync(user!.Value, later)).GetProperty("lines").EnumerateArray()).GetProperty("receiptAlsoIn").ValueKind);

        // The very same line again still stops where the category says so.
        var same = await WithReceiptAsync((75m, day.AddDays(1)));
        var stopped = await SendAsync(same);
        Assert.Equal(HttpStatusCode.Conflict, stopped.Status);
        Assert.Contains("blocked_by_flags", stopped.Body, StringComparison.Ordinal);

        // Whoever reads a claim with its amounts is in the access log.
        Assert.True(await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.expense_claims' and entity_id = $2 and 'total_amount' = any(fields)", o.Approver, later) > 0);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EXP-03")]
    [Trait("Requirement", "GHR-06")]
    public async Task G29_B135_FR_HRM_EXP_03_a_manager_reads_whose_claims_and_trips_a_page_holds_for_the_own_team_only()
    {
        var o = await OrgAsync();
        var manager = await _h.UserAsync(Ct, null, "line_manager");
        var boss = await HireAsync(o);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, manager, boss.Employment);
        var (mine, member) = await HireAsync(o, manager: boss.Employment);
        var (_, stranger) = await HireAsync(o);
        var category = await CategoryAsync(o, Code("NM"));
        var claims = new[] { (await ClaimAsync(member!.Value, [Line(category, Today.AddDays(-2), 10m, o.Currency)])).Json.GetProperty("id").GetGuid(), (await ClaimAsync(stranger!.Value, [Line(category, Today.AddDays(-2), 11m, o.Currency)])).Json.GetProperty("id").GetGuid() };
        var trips = new[] { await DraftTripAsync(member.Value), await DraftTripAsync(stranger.Value) };
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, mine);
        var name = await _h.ScalarAsync<string>("select concat_ws(' ', p.first_name, p.middle_name, p.last_name) from hrm.employments e join hrm.persons p on p.id = e.person_id where e.id = $1", Ct, mine);
        foreach (var (route, ids) in new[] { (Claims, claims), ("/api/hrm/travel-requests", trips) })
        {
            var people = await _h.GetAsync(manager, $"{route}/people?ids={ids[0]}&ids={ids[1]}", Ct);
            Assert.True(people.Status == HttpStatusCode.OK, people.Body);
            var row = Assert.Single(people.Json.GetProperty("items").EnumerateArray());
            Assert.Equal((ids[0], number, name), (row.GetProperty("id").GetGuid(), row.GetProperty("employeeNo").GetString(), row.GetProperty("name").GetString()));
            Assert.Equal(2, (await _h.GetAsync(o.Finance, $"{route}/people?ids={ids[0]}&ids={ids[1]}", Ct)).Json.GetProperty("items").GetArrayLength());
            Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(manager, $"{route}/people", Ct)).Status);
        }

        async Task<Guid> DraftTripAsync(Guid user)
        {
            var made = await _h.PostAsync(user, "/api/hrm/travel-requests", new
            {
                purpose = "Client visit", startDate = Iso(Today.AddDays(3)), endDate = Iso(Today.AddDays(4)), estimatedCost = 200m, submit = false,
                legs = new[] { new { fromPlace = "Lahore", toPlace = "Karachi", travelOn = Iso(Today.AddDays(3)), mode = "air" } },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }
    }
}
