using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Expenses;

/// <summary>
/// Corporate card statements of slice S1.75d through the real API pipeline, the real access engine and a real PostgreSQL (FR-HRM-EXP-08, FR-XM-32): an import matches the transactions that
/// name a claim number or fit exactly one claim line by amount and day, leaves the ambiguous ones, never matches one claim line twice, lets a person choose, unmatch or ignore with a reason,
/// refuses a transaction on one's own card and a caller without the permission.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CardStatementTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> UserAsync()
    {
        var user = await _h.UserAsync(Ct);
        var role = await _h.RoleAsync(Ct, ["hrm.card_statements.manage", "hrm.card_statements.read", "hrm.card_statement_lines.read"], [("*", "all")], [("*", "class:salary", "editable")]);
        await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private async Task<Guid> EmploymentAsync(Guid company, Guid? user = null) =>
        (Guid)(await _h.RowAsync("hrm.employments", company, user is null ? null : new Dictionary<string, object?> { ["user_ref"] = user }, Ct))["id"]!;

    private async Task<Guid> ClaimLineAsync(Guid company, Guid employment, string claimNo, decimal amount, DateOnly date, string status = "approved")
    {
        var claim = await _h.RowAsync("hrm.expense_claims", company, new Dictionary<string, object?>
        {
            ["employment_id"] = employment, ["claim_no"] = claimNo, ["currency_code"] = "PKR", ["total_amount"] = amount, ["status"] = status, ["reimburse_via"] = "payroll",
        }, Ct);
        var line = await _h.RowAsync("hrm.expense_claim_lines", company, new Dictionary<string, object?>
        {
            ["claim_id"] = claim["id"], ["amount"] = amount, ["expense_date"] = date, ["original_currency_code"] = null, ["original_amount"] = null, ["exchange_rate"] = null, ["rate_date"] = null,
        }, Ct);
        return (Guid)line["id"]!;
    }

    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task FR_HRM_EXP_08_an_import_matches_by_claim_number_and_by_amount_and_day_and_leaves_the_ambiguous_ones()
    {
        var company = await _h.CompanyAsync(Ct);
        var user = await UserAsync();
        var holder = await EmploymentAsync(company);
        var day = _h.Today.AddDays(-5);
        var byNumber = await ClaimLineAsync(company, holder, "EXP-9001", 250m, day.AddDays(9));
        var byAmount = await ClaimLineAsync(company, holder, "EXP-9002", 333m, day);
        await ClaimLineAsync(company, holder, "EXP-9003", 777m, day);
        await ClaimLineAsync(company, holder, "EXP-9004", 777m, day);
        await ClaimLineAsync(company, holder, "EXP-9005", 555m, day, "draft");

        var import = await _h.PostAsync(user, "/api/hrm/card-statements", new
        {
            companyId = company, statementRef = "ST-" + Guid.NewGuid().ToString("N")[..8], currencyCode = "PKR", paidBy = "employee", cardIssuer = "TEST BANK",
            lines = new object[]
            {
                new { date = Day(day), amount = 250m, reference = "exp-9001", merchant = "Hotel" },
                new { date = Day(day), amount = 333m, merchant = "Fuel" },
                new { date = Day(day), amount = 777m, merchant = "Taxi" },
                new { date = Day(day), amount = 555m, merchant = "Draft claim only" },
            },
        }, Ct);
        Assert.True(import.Status == HttpStatusCode.Created, import.Body);
        Assert.Equal(2, import.Json.GetProperty("matched").GetInt32());
        Assert.Equal(2, import.Json.GetProperty("unmatched").GetInt32());
        var statement = import.Json.GetProperty("id").GetGuid();

        Assert.Equal(byNumber, await _h.ScalarAsync<Guid>("select claim_line_id from hrm.card_statement_lines where statement_id = $1 and match_method = 'reference'", Ct, statement));
        Assert.Equal(byAmount, await _h.ScalarAsync<Guid>("select claim_line_id from hrm.card_statement_lines where statement_id = $1 and match_method = 'amount_date'", Ct, statement));

        var again = await _h.PostAsync(user, $"/api/hrm/card-statements/{statement}/rematch", null, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.Equal(0, again.Json.GetProperty("matched").GetInt32());

        var duplicate = await _h.PostAsync(user, "/api/hrm/card-statements", new { companyId = company, statementRef = await _h.ScalarAsync<string>("select statement_ref from hrm.card_statements where id = $1", Ct, statement), currencyCode = "PKR", paidBy = "employee", lines = new[] { new { date = Day(day), amount = 1m } } }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.Status);
    }

    [Fact]
    public async Task FR_HRM_EXP_08_a_person_chooses_unmatches_or_ignores_and_a_claim_line_is_matched_only_once()
    {
        var company = await _h.CompanyAsync(Ct);
        var user = await UserAsync();
        var holder = await EmploymentAsync(company);
        var day = _h.Today.AddDays(-3);
        var first = await ClaimLineAsync(company, holder, "EXP-9101", 400m, day);
        var second = await ClaimLineAsync(company, holder, "EXP-9102", 400m, day);
        var statement = (await _h.PostAsync(user, "/api/hrm/card-statements", new
        {
            companyId = company, statementRef = "ST-" + Guid.NewGuid().ToString("N")[..8], currencyCode = "PKR", paidBy = "employee",
            lines = new[] { new { date = Day(day), amount = 400m }, new { date = Day(day), amount = 400m }, new { date = Day(day), amount = 9m } },
        }, Ct)).Json.GetProperty("id").GetGuid();
        var items = (await _h.GetAsync(user, $"/api/hrm/card-statements/{statement}/lines?status=unmatched", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, items.Count);
        var lines = items.OrderBy(i => decimal.Parse(i.GetProperty("amount").GetString()!, System.Globalization.CultureInfo.InvariantCulture) == 400m ? 0 : 1).Select(i => i.GetProperty("id").GetGuid()).ToList(); // the two 400 lines first, the small one last

        var candidates = await _h.GetAsync(user, $"/api/hrm/card-statement-lines/{lines[0]}/candidates", Ct);
        Assert.True(candidates.Json.GetProperty("items").GetArrayLength() == 2, candidates.Body);

        var chosen = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[0]}/match", new { claimLineId = first }, Ct);
        Assert.True(chosen.Status == HttpStatusCode.OK, chosen.Body);
        Assert.Equal("manual", chosen.Json.GetProperty("method").GetString());
        var taken = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[1]}/match", new { claimLineId = first }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, taken.Status);
        var other = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[1]}/match", new { claimLineId = second }, Ct);
        Assert.True(other.Status == HttpStatusCode.OK, other.Body);

        var noReason = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[2]}/ignore", new { reason = " " }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);
        var ignored = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[2]}/ignore", new { reason = "Personal purchase, repaid" }, Ct);
        Assert.True(ignored.Status == HttpStatusCode.OK, ignored.Body);

        var undone = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[0]}/unmatch", null, Ct);
        Assert.True(undone.Status == HttpStatusCode.OK, undone.Body);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.card_statement_lines where id = $1 and claim_line_id is not null", Ct, lines[0]));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{lines[0]}/unmatch", null, Ct)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_EXP_08_FR_XM_32_nobody_matches_a_transaction_on_their_own_card_and_a_caller_without_the_permission_is_refused(bool elsewhere)
    {
        var company = await _h.CompanyAsync(Ct);
        var user = await UserAsync();
        var own = await EmploymentAsync(company, null);
        await _h.LinkAsync(own, user, elsewhere, Ct);
        var day = _h.Today.AddDays(-2);
        var claimLine = await ClaimLineAsync(company, own, "EXP-9201", 120m, day);
        var statement = (await _h.PostAsync(user, "/api/hrm/card-statements", new
        {
            companyId = company, statementRef = "ST-" + Guid.NewGuid().ToString("N")[..8], currencyCode = "PKR", paidBy = "employee", lines = new[] { new { employmentId = own, date = Day(day), amount = 120m } },
        }, Ct)).Json.GetProperty("id").GetGuid();

        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.card_statement_lines where statement_id = $1 and match_status = 'matched'", Ct, statement));
        var line = (await _h.GetAsync(user, $"/api/hrm/card-statements/{statement}/lines", Ct)).Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        var refused = await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{line}/match", new { claimLineId = claimLine }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"/api/hrm/card-statement-lines/{line}/ignore", new { reason = "x" }, Ct)).Status);

        var plain = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, "/api/hrm/card-statements", new { companyId = company, statementRef = "ST-X", currencyCode = "PKR", paidBy = "employee", lines = new[] { new { date = Day(day), amount = 1m } } }, Ct)).Status);
    }
}
