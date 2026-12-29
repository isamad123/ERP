#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Leave;

/// <summary>
/// "This leave year" of every view of leave balances and of leave taken (R-3221; FR-HRM-LVE-10, -13, FR-HRM-RPT-01, FR-HRM-WSP-27): the leave year in force on the company's day, for its company and leave type. One customer with
/// two companies: the first begins its leave year in July, the second in January, except that the policy of its permanent people begins one leave type in July. The clock stands on 1 January, 30 June and 1 July.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LeaveYearsInForceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Summary = "/api/hrm/leave/reports/balance_summary";
    private const string TakenReport = "/api/hrm/leave/reports/leave_taken";
    private AccessHarness _h = null!;
    private int _year;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "lyr");
        _h.Clock.Reset();
        _year = _h.Today.Year + 1;
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    /// <summary>Ten in the morning of the day in Karachi.</summary>
    private void On(DateOnly day) => _h.Clock.Advance(new DateTimeOffset(day.ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow);

    private sealed record Company(Guid Id, (Guid OrgUnit, Guid Branch) Place);

    private async Task<Company> CompanyAsync()
    {
        var id = await _h.CompanyAsync(Ct);
        return new Company(id, await _h.PlaceAsync(id, Ct));
    }

    private async Task<Guid> HireAsync(Guid hr, Company company, string type = "permanent")
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(hr, "/api/hrm/employments", EmploymentTestSupport.HireBody(company.Id, company.Place, person: person, joining: Iso(new DateOnly(_year - 2, 1, 5))), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var id = hired.Json.GetProperty("id").GetGuid();
        await _h.ExecAsync("update hrm.employments set employee_type = $2 where id = $1 and employee_type <> $2", Ct, id, type);
        return id;
    }

    private async Task<(Guid Id, string Code)> TypeAsync(Guid hr, Company company, string code)
    {
        var made = await _h.PostAsync(hr, "/api/hrm/leave-types", new
        {
            companyId = company.Id, code, nameI18n = new { en = code, ur = code }, isPaid = true, counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return (made.Json.GetProperty("id").GetGuid(), code);
    }

    private async Task GrantAsync(Guid hr, Guid employment, Guid type, decimal quantity, DateOnly day)
    {
        var made = await _h.PostAsync(hr, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = type, kind = "grant", quantity, entryDate = Iso(day), reason = "TEST" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
    }

    /// <summary>One approved day of leave.</summary>
    private async Task TakeAsync(Company company, Guid employment, Guid type, DateOnly day)
    {
        var request = (Guid)(await _h.RowAsync("hrm.leave_requests", company.Id, new Dictionary<string, object?> { ["employment_id"] = employment, ["leave_type_id"] = type, ["start_date"] = day, ["end_date"] = day, ["status"] = "approved" }, Ct))["id"]!;
        await _h.RowAsync("hrm.leave_request_days", company.Id, new Dictionary<string, object?>
        {
            ["leave_request_id"] = request, ["employment_id"] = employment, ["company_id"] = company.Id, ["leave_date"] = day, ["quantity"] = 1m, ["is_paid"] = true, ["request_status"] = "approved",
        }, Ct);
    }

    private async Task<JsonElement> OkAsync(Guid user, string path)
    {
        var answer = await _h.GetAsync(user, path, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, path + " " + answer.Body);
        return answer.Json;
    }

    private static List<(Guid Person, string Type, int Year, decimal Balance)> Rows(JsonElement report) =>
        [.. report.GetProperty("items").EnumerateArray().Select(r => (r.GetProperty("employmentId").GetGuid(), r.GetProperty("leaveTypeCode").GetString()!, r.GetProperty("leaveYear").GetInt32(), r.GetProperty("balance").GetDecimal()))];

    private static List<(Guid Person, string Type, string Month)> Taken(JsonElement report) =>
        [.. report.GetProperty("items").EnumerateArray().Select(r => (r.GetProperty("employmentId").GetGuid(), r.GetProperty("leaveTypeCode").GetString()!, r.GetProperty("month").GetString()!)).Order()];

    [Fact]
    public async Task R_3221_FR_HRM_LVE_10_13_FR_HRM_RPT_01_FR_HRM_WSP_27_every_view_of_balances_and_of_leave_taken_shows_the_leave_year_in_force_of_each_company_and_leave_type()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (july, january) = (await CompanyAsync(), await CompanyAsync());
        var set = await _h.PutAsync(await _h.UserAsync(Ct, null, "tenant_admin"), "/api/cfg/settings/hrm.leave.year_start_month", new { layer = "company", scopeId = july.Id, value = 7, reason = "TEST" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var (annual, casual, special) = (await TypeAsync(hr, july, "JUL"), await TypeAsync(hr, january, "JAN"), await TypeAsync(hr, january, "SPECIAL"));
        var from = new DateOnly(_year - 2, 1, 1);
        object[] permanent = [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }];
        object[] contract = [new { attribute = "employee_type", @operator = "in", values = new[] { "contract" } }];
        var manual = new { model = "manual" };
        var (first, _) = await _h.ActivePolicyAsync(hr, july.Id, "leave", new { types = new object[] { new { leaveType = annual.Code, entitlement = manual } } }, from, Ct);
        var (moved, _) = await _h.ActivePolicyAsync(hr, january.Id, "leave", new { types = new object[] { new { leaveType = casual.Code, entitlement = manual }, new { leaveType = special.Code, yearStartMonth = 7, entitlement = manual } } }, from, Ct);
        var (plain, _) = await _h.ActivePolicyAsync(hr, january.Id, "leave", new { types = new object[] { new { leaveType = casual.Code, entitlement = manual }, new { leaveType = special.Code, entitlement = manual } } }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(hr, july.Id, "leave", from, Ct, (first, 1, permanent))).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(hr, january.Id, "leave", from, Ct, (moved, 1, permanent), (plain, 2, contract))).Status);

        var people = new List<Guid>();
        for (var i = 0; i < 5; i++) // five: the smallest group the executive dashboard shows
        {
            people.Add(await HireAsync(hr, july));
        }

        var (p, q) = (await HireAsync(hr, january), await HireAsync(hr, january, "contract"));
        var (december, newYear, julyFirst) = (new DateOnly(_year - 1, 12, 15), new DateOnly(_year, 1, 1), new DateOnly(_year, 7, 1));
        On(julyFirst);
        foreach (var person in people)
        {
            await GrantAsync(hr, person, annual.Id, 10m, december);
            await GrantAsync(hr, person, annual.Id, 12m, julyFirst);
        }

        await GrantAsync(hr, p, casual.Id, 5m, december);
        await GrantAsync(hr, p, casual.Id, 7m, newYear);
        await GrantAsync(hr, p, special.Id, 3m, december);
        await GrantAsync(hr, q, special.Id, 2m, december);
        await GrantAsync(hr, q, special.Id, 4m, newYear);
        var (june, november) = (new DateOnly(_year - 1, 6, 15), new DateOnly(_year - 1, 11, 10));
        foreach (var day in new[] { june, november, julyFirst })
        {
            await TakeAsync(july, people[0], annual.Id, day);
        }

        foreach (var day in new[] { november, newYear })
        {
            await TakeAsync(january, p, casual.Id, day);
        }

        await TakeAsync(january, p, special.Id, november.AddDays(1)); // one leave a day
        await TakeAsync(january, q, special.Id, november);
        static string Month(DateOnly day) => Iso(new DateOnly(day.Year, day.Month, 1));
        var types = new Dictionary<string, Guid> { [annual.Code] = annual.Id, [casual.Code] = casual.Id, [special.Code] = special.Id };

        foreach (var (day, julyYear, days) in new[] { (newYear, _year - 1, 10m), (new DateOnly(_year, 6, 30), _year - 1, 10m), (julyFirst, _year, 12m) })
        {
            On(day);
            List<(Guid Who, string Type, int Year, decimal Balance)> expected = [.. people.Select(x => (x, annual.Code, julyYear, days)), (p, casual.Code, _year, 7m), (q, special.Code, _year, 4m)];
            if (day < julyFirst)
            {
                expected.Add((p, special.Code, _year - 1, 3m)); // from July on this person has nothing in the new year of the type yet
            }

            // Both companies in one view, then each alone; every row says what the person's own balance says on that day.
            var all = await OkAsync(hr, Summary);
            Assert.Equal(expected.Order().ToList(), Rows(all).Order().ToList());
            Assert.Equal(expected.Where(x => people.Contains(x.Who)).Order().ToList(), Rows(await OkAsync(hr, $"{Summary}?companyId={july.Id}")).Order().ToList());
            Assert.Equal(expected.Where(x => !people.Contains(x.Who)).Order().ToList(), Rows(await OkAsync(hr, $"{Summary}?companyId={january.Id}")).Order().ToList());
            foreach (var row in expected)
            {
                var own = (await OkAsync(hr, $"/api/hrm/employments/{row.Who}/leave-balances?leaveTypeId={types[row.Type]}")).GetProperty("balances")[0];
                Assert.Equal((row.Year, row.Balance), (own.GetProperty("leaveYear").GetInt32(), own.GetProperty("balance").GetDecimal()));
            }

            // The liability is about the same people; the tile adds the same balances up, names the years, and the lists behind it show the same rows.
            Assert.Equal(expected.Select(x => x.Who).Distinct().Count(), (await OkAsync(hr, "/api/hrm/leave/liability")).GetProperty("total").GetInt32());
            foreach (var (query, rows) in new[] { (string.Empty, expected), ($"?companyId={july.Id}", expected.Where(x => people.Contains(x.Who)).ToList()), ($"?companyId={january.Id}", expected.Where(x => !people.Contains(x.Who)).ToList()) })
            {
                var tile = (await OkAsync(hr, "/api/hrm/hr-dashboard" + query)).GetProperty("tiles").GetProperty("leaveLiability");
                var years = rows.Select(x => x.Year).Distinct().Order().ToList();
                Assert.Equal(years, tile.GetProperty("leaveYears").EnumerateArray().Select(y => y.GetInt32()));
                Assert.Equal(years.Count == 1 ? years[0] : (int?)null, tile.GetProperty("leaveYear").ValueKind == JsonValueKind.Null ? null : tile.GetProperty("leaveYear").GetInt32());
                Assert.Equal(rows.GroupBy(x => x.Type).Select(g => (g.Key, (long)g.Count(), g.Sum(x => x.Balance))).Order(),
                    tile.GetProperty("byType").EnumerateArray().Select(t => (t.GetProperty("code").GetString()!, t.GetProperty("people").GetInt64(), decimal.Parse(t.GetProperty("balance").GetString()!, CultureInfo.InvariantCulture))).Order());
                var drill = tile.GetProperty("drill").GetProperty("query").EnumerateObject().Select(v => $"{v.Name}={v.Value}");
                Assert.Equal(rows.Count, (await OkAsync(hr, $"{Summary}?{string.Join('&', drill)}")).GetProperty("total").GetInt32());
            }

            // The executive figure of the first company: the leave added in its year in force.
            var executive = await OkAsync(hr, $"/api/hrm/executive/dashboard?companyId={july.Id}&from={Iso(day.AddDays(-30))}&to={Iso(day)}&codes=leave_utilisation");
            Assert.Equal(5 * days, decimal.Parse(Assert.Single(executive.GetProperty("tiles").EnumerateArray()).GetProperty("values").GetProperty("added").GetString()!, CultureInfo.InvariantCulture));

            // Leave taken, with no first day asked for: since the leave year in force began, for each company and leave type; a first day that is asked for stays as it is.
            List<(Guid, string, string)> taken = day < julyFirst
                ? [(people[0], annual.Code, Month(november)), (p, casual.Code, Month(newYear)), (p, special.Code, Month(november))]
                : [(people[0], annual.Code, Month(julyFirst)), (p, casual.Code, Month(newYear))];
            Assert.Equal(taken.Order().ToList(), Taken(await OkAsync(hr, TakenReport)));
            Assert.Equal(taken.Where(x => x.Item1 == people[0]).ToList(), Taken(await OkAsync(hr, $"{TakenReport}?companyId={july.Id}")));
            Assert.Equal(new[] { (people[0], annual.Code, Month(june)), (people[0], annual.Code, Month(november)) }.Order().ToList(),
                Taken(await OkAsync(hr, $"{TakenReport}?companyId={july.Id}&from={_year - 1}-06-01&to={_year - 1}-12-31")));

            // A year that is asked for stays the year that is asked for.
            Assert.Equal(new[] { (p, casual.Code, _year - 1, 5m), (p, special.Code, _year - 1, 3m), (q, special.Code, _year - 1, 2m) }.Order(),
                Rows(await OkAsync(hr, $"{Summary}?companyId={january.Id}&leaveYear={_year - 1}")).Order());
        }

        // A company without a balance: the tile still names the year in force.
        On(newYear);
        var empty = await CompanyAsync();
        Assert.Equal(_year, (await OkAsync(hr, $"/api/hrm/hr-dashboard?companyId={empty.Id}")).GetProperty("tiles").GetProperty("leaveLiability").GetProperty("leaveYear").GetInt32());
    }
}
