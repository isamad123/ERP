using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Org;

/// <summary>Fiscal calendars through the API (slice S1.74c, FR-KRN-ORG-05, R-1705).</summary>
[Collection(TenancyGroup.Name)]
public sealed class FiscalCalendarTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static void Expect(HttpStatusCode expected, Erp.IntegrationTests.Identity.Answer answer) =>
        Assert.True(answer.Status == expected, $"expected {expected}, got {answer.Status}: {answer.Body}");

    [Fact]
    public async Task FR_KRN_ORG_05_S174c_a_year_is_generated_once_periods_move_forward_and_a_closed_one_is_final()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var company = await _h.DefaultCompanyAsync(Ct);
        var code = "fy_" + Guid.NewGuid().ToString("N")[..8];
        var created = await _h.PostAsync(admin, "/api/org/fiscal-calendars",
            new { companyId = company, code, name = new { en = "Fiscal", ur = "مالیاتی" }, pattern = "monthly", startMonth = 7, adjustmentPeriods = 1 }, Ct);
        Expect(HttpStatusCode.Created, created);
        var calendar = JsonDocument.Parse(created.Body).RootElement.GetProperty("id").GetGuid();
        Expect(HttpStatusCode.Conflict, await _h.PostAsync(admin, "/api/org/fiscal-calendars",
            new { companyId = company, code, name = new { en = "Fiscal" }, pattern = "monthly", startMonth = 7, adjustmentPeriods = 0 }, Ct));

        var year = $"/api/org/fiscal-calendars/{calendar}/years";
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, year, new { fiscalYear = 2027, startsOn = "2026-07-01", fiftyThreeWeeks = false }, Ct));
        Assert.Contains("errors.org.fiscal_year_exists", (await _h.PostAsync(admin, year, new { fiscalYear = 2027, startsOn = "2026-07-01", fiftyThreeWeeks = false }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.org.fiscal_year_overlap", (await _h.PostAsync(admin, year, new { fiscalYear = 2028, startsOn = "2026-07-01", fiftyThreeWeeks = false }, Ct)).Body, StringComparison.Ordinal);

        await using var owner = await _h.OwnerAsync(null, Ct);
        Assert.Equal(13L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from org.fiscal_periods where calendar_id = $1", Ct, calendar));
        var first = await AccessHarness.ScalarAsync<Guid>(owner, "select id from org.fiscal_periods where calendar_id = $1 and number = 1", Ct, calendar);
        var path = $"/api/org/fiscal-periods/{first}/status";

        Assert.Contains("errors.org.fiscal_status", (await _h.PostAsync(admin, path, new { status = "closed", reason = "x", rowVersion = 1 }, Ct)).Body, StringComparison.Ordinal);
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, path, new { status = "open", rowVersion = 1 }, Ct));
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, path, new { status = "soft_closed", rowVersion = 2 }, Ct));
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, path, new { status = "open", rowVersion = 3 }, Ct));
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, path, new { status = "soft_closed", rowVersion = 4 }, Ct));
        Assert.Contains("errors.org.fiscal_reason", (await _h.PostAsync(admin, path, new { status = "closed", rowVersion = 5 }, Ct)).Body, StringComparison.Ordinal);
        Expect(HttpStatusCode.OK, await _h.PostAsync(admin, path, new { status = "closed", reason = "Month end", rowVersion = 5 }, Ct));
        Assert.Contains("errors.org.fiscal_status", (await _h.PostAsync(admin, path, new { status = "open", rowVersion = 6 }, Ct)).Body, StringComparison.Ordinal);

        // The database holds the rule even for its owner.
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(owner, "update org.fiscal_periods set status = 'open' where id = $1", Ct, first));
        Assert.Equal("ck_fiscal_periods_status", refused.ConstraintName);
        Assert.Equal(("Month end", true), (await AccessHarness.ScalarAsync<string>(owner, "select close_reason from org.fiscal_periods where id = $1", Ct, first),
            await AccessHarness.ScalarAsync<long>(owner, "select count(*) from aud.change_log where entity_type = 'org.fiscal_periods' and entity_id = $1", Ct, first) >= 5));

        var clerk = await _h.UserAsync(Ct, null, "business_user");
        Expect(HttpStatusCode.Forbidden, await _h.PostAsync(clerk, year, new { fiscalYear = 2030, startsOn = "2029-07-01", fiftyThreeWeeks = false }, Ct));
    }
}
