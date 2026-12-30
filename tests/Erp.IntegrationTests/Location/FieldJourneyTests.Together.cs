using System.Net;
using System.Text.Json;

namespace Erp.IntegrationTests.Location;

/// <summary>X1 (CR-247, R-3334, R-3335; completes R-1918): one person's assignments are counted together, and a unit that grows past the number asks for a second person by itself.</summary>
public sealed partial class FieldJourneyTests
{
    private async Task<JsonElement> RowAsync(LocationRig r) =>
        (await _h.GetAsync(r.Org.Hr, $"{Assignments}?companyId={r.Org.Company}", Ct)).Json.GetProperty("items").EnumerateArray().First(i => i.GetProperty("targetKind").GetString() == "unit");

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3334_everybody_one_person_has_assigned_counts_not_one_assignment_alone()
    {
        var r = await LocationRig.CreateAsync(_h);
        await AllowAloneAsync(r, 2);
        var tomorrow = r.FirstDay.AddDays(1);
        var (third, _) = await r.Org.HireAsync();
        var first = await AssignedAsync(r, tomorrow, r.Employment);
        await AssignedAsync(r, tomorrow, r.ManagerEmployment);

        // Two together; the same person named again is no third one; another person is.
        await AssignedAsync(r, tomorrow, r.Employment);
        var preview = await _h.PostAsync(r.Org.Hr, Assignments + "/preview", Named(r, tomorrow, employments: third), Ct);
        Assert.Equal((1, 3, true), (preview.Json.GetProperty("total").GetInt32(), preview.Json.GetProperty("inAll").GetInt32(), preview.Json.GetProperty("needsSecondPerson").GetBoolean()));
        var held = await _h.PostAsync(r.Org.Hr, Assignments, Named(r, tomorrow, employments: third), Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);

        // The second person reads how many it makes in all; somebody else who has assigned nobody counts from nothing.
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        var pending = (await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == held.Json.GetProperty("requestId").GetGuid());
        Assert.Equal("3", pending.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("label").GetString() == "hrm.field_journey.detail.in_all").GetProperty("text").GetString());
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(second, Assignments, Named(r, tomorrow, employments: third), Ct)).Status);

        // The assignment being changed counts as it will be; one that has ended counts no more.
        var swapped = await _h.PostAsync(r.Org.Hr, $"{Assignments}/{first.GetProperty("id").GetGuid()}/change", Named(r, tomorrow, null, 1, r.ManagerEmployment), Ct);
        Assert.True(swapped.Status == HttpStatusCode.Created, swapped.Body);
        var (fourth, fifth) = ((await r.Org.HireAsync()).Employment, (await r.Org.HireAsync()).Employment);
        var parallel = await Trails.TrailCoverTests.TogetherAsync(_h, "hrm.field_journeys:" + r.Org.Company.ToString("D"),
            [.. new[] { fourth, fifth }.Select(p => (Func<Task<Identity.Answer>>)(() => _h.PostAsync(second, Assignments, Named(r, tomorrow, employments: p), Ct)))]);
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Accepted], parallel.Select(p => p.Status).Order());
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3335_a_unit_that_grows_past_the_number_keeps_its_people_and_asks_a_second_person_for_the_others()
    {
        var r = await LocationRig.CreateAsync(_h);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Org.Hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        await AllowAloneAsync(r, 2);
        var unit = await SecondUnitAsync(r);
        var place = (unit, r.Org.Place.Branch);
        var (one, _) = await r.Org.HireAsync(place: place);
        var tomorrow = r.FirstDay.AddDays(1);
        var made = await _h.PostAsync(r.Org.Hr, Assignments, new { companyId = r.Org.Company, targetKind = "unit", orgUnitId = unit, validFrom = Iso(tomorrow) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal(0, (await RowAsync(r)).GetProperty("employmentIds").GetArrayLength()); // who it named is kept, not listed as names

        // Up to the number newcomers are covered as before, and nobody is asked.
        var (two, _) = await r.Org.HireAsync(place: place);
        r.ClockTo(1, "00:20");
        await RecordDayAsync();
        Assert.Equal((true, true), ((await DayAsync(r.Org.Hr, one, tomorrow)).Assigned, (await DayAsync(r.Org.Hr, two, tomorrow)).Assigned));
        Assert.Equal(0, (await RowAsync(r)).GetProperty("waitingPeople").GetInt32());

        // Beyond it, those counted when it was made stay, the others wait, and one request is made, however often the days are recorded.
        var (three, _) = await r.Org.HireAsync(place: place);
        Assert.Equal(2, (await RowAsync(r)).GetProperty("waitingPeople").GetInt32());
        Task<long> AskedAsync() => CountAsync("select count(*) from iam.maker_checker_requests where action_type = 'hrm.field_journey.assign' and payload ->> 'companyId' = $1::uuid::text and payload ->> 'maker' is not null", r.Org.Company);
        r.ClockTo(2, "00:20");
        foreach (var recorded in new[] { false, true }) // the same whether the day is written down already or worked out for one person
        {
            if (recorded)
            {
                await RecordDayAsync();
            }

            Assert.Equal((true, false, false), ((await DayAsync(r.Org.Hr, one, r.FirstDay.AddDays(2))).Assigned, (await DayAsync(r.Org.Hr, two, r.FirstDay.AddDays(2))).Assigned, (await DayAsync(r.Org.Hr, three, r.FirstDay.AddDays(2))).Assigned));
        }

        Assert.Equal(1L, await AskedAsync());
        r.ClockTo(3, "00:20");
        await RecordDayAsync();
        Assert.Equal(1L, await AskedAsync());
        var day = r.FirstDay.AddDays(3);
        Assert.Equal((true, false, false), ((await DayAsync(r.Org.Hr, one, day)).Assigned, (await DayAsync(r.Org.Hr, two, day)).Assigned, (await DayAsync(r.Org.Hr, three, day)).Assigned));
        var row = await RowAsync(r);
        Assert.True(row.GetProperty("changeWaiting").GetBoolean());

        // The maker of the assignment does not decide it, though the system asked; somebody else reads why it is there.
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        var request = (await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray()
            .Single(p => p.GetProperty("details").EnumerateArray().Any(d => d.GetProperty("label").GetString() == "hrm.field_journey.detail.grown" && d.GetProperty("text").GetString() == "2")).GetProperty("id").GetGuid();
        Assert.Contains("errors.hrm.field_journey.own_approval", (await ApproveAsync(r.Org.Hr, request)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.field_journey.own_approval", (await RejectAsync(r.Org.Hr, request)).Body, StringComparison.Ordinal);
        var approved = await ApproveAsync(second, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journeys where series_id = $1 and version_no = 2 and created_by = $2 and approved_by = $3 and people_count = 3 and valid_from = $4",
            row.GetProperty("seriesId").GetGuid(), r.Org.Hr, second, r.FirstDay.AddDays(4)));

        // From the next day everybody, also somebody who joins after the approval.
        var (four, _) = await r.Org.HireAsync(place: place);
        r.ClockTo(4, "00:20");
        await RecordDayAsync();
        foreach (var person in new[] { one, two, three, four })
        {
            Assert.True((await DayAsync(r.Org.Hr, person, r.FirstDay.AddDays(4))).Assigned);
        }
    }

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3337_a_unit_without_its_first_people_stored_keeps_those_it_named_then_and_has_them_written_down()
    {
        var r = await LocationRig.CreateAsync(_h);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Org.Hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        await AllowAloneAsync(r, 1);
        var unit = await SecondUnitAsync(r);
        var place = (unit, r.Org.Place.Branch);
        var (one, _) = await r.Org.HireAsync(place: place);
        var tomorrow = r.FirstDay.AddDays(1);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Org.Hr, Assignments, new { companyId = r.Org.Company, targetKind = "unit", orgUnitId = unit, validFrom = Iso(tomorrow) }, Ct)).Status);
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await Access.AccessHarness.ExecAsync(owner, "alter table hrm.field_journey_members disable trigger user", Ct); // as an assignment of before R-3335 stands in the database
            await Access.AccessHarness.ExecAsync(owner, "delete from hrm.field_journey_members where company_id = $1", Ct, r.Org.Company);
            await Access.AccessHarness.ExecAsync(owner, "alter table hrm.field_journey_members enable trigger user", Ct);
        }

        r.ClockTo(1, "00:10");
        var (two, _) = await r.Org.HireAsync(place: place);
        Assert.Equal((true, false), ((await DayAsync(r.Org.Hr, one, tomorrow)).Assigned, (await DayAsync(r.Org.Hr, two, tomorrow)).Assigned));
        await RecordDayAsync();
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.field_journey_members where company_id = $1", r.Org.Company));
        Assert.Equal((true, false), ((await DayAsync(r.Org.Hr, one, tomorrow)).Assigned, (await DayAsync(r.Org.Hr, two, tomorrow)).Assigned));
    }
}
