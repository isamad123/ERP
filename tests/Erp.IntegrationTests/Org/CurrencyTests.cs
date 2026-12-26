using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Org;

/// <summary>Currencies and exchange rates (slice S1.74c, FR-KRN-LOC-04, R-1708): rounding, rate types, rates that are only superseded, an all-or-nothing import.</summary>
[Collection(TenancyGroup.Name)]
public sealed class CurrencyTests(TenancyFixture fx) : IAsyncLifetime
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

    private static object Currency(string? code, string symbol, int decimals, decimal? step) =>
        new { code, name = new { en = "Test currency " + symbol }, symbol, decimals, roundingIncrement = step, isActive = true };

    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);

    /// <summary>A code no other test of this customer uses.</summary>
    private async Task<string> NewCodeAsync()
    {
        await using var owner = await _h.OwnerAsync(null, Ct);
        while (true)
        {
            var code = "Q" + (char)('A' + Random.Shared.Next(16)) + (char)('A' + Random.Shared.Next(26));
            if (_taken.Add(code) && await AccessHarness.ScalarAsync<long>(owner, "select count(*) from ref.currencies where code = $1", Ct, code) == 0)
            {
                return code;
            }
        }
    }

    private async Task<HttpResponseMessage> ImportAsync(Guid user, string csv)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "rates.csv");
        return await client.PostAsync(new Uri("/api/ref/exchange-rates/import", UriKind.Relative), form, Ct);
    }

    [Fact]
    public async Task FR_KRN_LOC_04_S174c_a_currency_has_decimals_and_a_rounding_step_and_a_new_rate_supersedes_the_old_one()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (from, to) = (await NewCodeAsync(), await NewCodeAsync());
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/currencies", Currency(from, "A", 2, 0.05m), Ct));
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/currencies", Currency(to, "B", 0, 1m), Ct));
        Expect(HttpStatusCode.Conflict, await _h.PostAsync(admin, "/api/ref/currencies", Currency(to, "B", 0, null), Ct));
        foreach (var bad in new[] { Currency("xq", "C", 2, null), Currency("QQQ", "C", 2, 0.005m), Currency("QQQ", "C", 5, null) })
        {
            Assert.Contains("errors.org.currency_code", (await _h.PostAsync(admin, "/api/ref/currencies", bad, Ct)).Body, StringComparison.Ordinal);
        }

        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, "/api/ref/currencies/" + from, Currency(null, "A2", 3, 0.5m), Ct));
        var listed = (await _h.GetAsync(admin, "/api/ref/currencies", Ct)).Json.EnumerateArray().Single(c => c.GetProperty("code").GetString() == from);
        Assert.Equal(("A2", 3, 0.5m), (listed.GetProperty("symbol").GetString(), listed.GetProperty("decimals").GetInt32(), listed.GetProperty("roundingIncrement").GetDecimal()));

        var created = await _h.PostAsync(admin, "/api/ref/exchange-rate-types", new { code = "daily_" + Guid.NewGuid().ToString("N")[..6], name = new { en = "Daily" } }, Ct);
        Expect(HttpStatusCode.Created, created);
        var type = created.Json.GetProperty("id").GetGuid();
        object Rate(decimal rate) => new { rateTypeId = type, fromCurrency = from, toCurrency = to, rateDate = "2026-01-15", rate };
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/exchange-rates", Rate(278.1234567891m), Ct));
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/exchange-rates", Rate(280m), Ct));
        foreach (var bad in new[] { 0m, -1m, 1.00000000001m })
        {
            Assert.Contains("errors.org.rate_invalid", (await _h.PostAsync(admin, "/api/ref/exchange-rates", Rate(bad), Ct)).Body, StringComparison.Ordinal);
        }

        await using var owner = await _h.OwnerAsync(null, Ct);
        Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from ref.exchange_rates where rate_type_id = $1", Ct, type));
        Assert.Equal(280m, await AccessHarness.ScalarAsync<decimal>(owner, "select rate from ref.exchange_rates where rate_type_id = $1 and superseded_at is null", Ct, type));
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(owner, "update ref.exchange_rates set rate = 1 where rate_type_id = $1", Ct, type));
        Assert.Equal("ck_exchange_rates_append", refused.ConstraintName);
        Assert.True(await AccessHarness.ScalarAsync<long>(owner, "select count(*) from aud.change_log where entity_type = 'ref.currencies'", Ct) >= 3);

        var clerk = await _h.UserAsync(Ct, null, "business_user");
        Expect(HttpStatusCode.Forbidden, await _h.PostAsync(clerk, "/api/ref/exchange-rates", Rate(1m), Ct));
        Expect(HttpStatusCode.Forbidden, await _h.PostAsync(clerk, "/api/ref/currencies", Currency("QQQ", "F", 2, null), Ct));
        Expect(HttpStatusCode.Forbidden, await _h.PostAsync(clerk, "/api/ref/exchange-rate-types", new { code = "nope", name = new { en = "Nope" } }, Ct));
        using var denied = await ImportAsync(clerk, "rate_type,from,to,date,rate\n");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var nobody = await _h.UserAsync(Ct);
        Expect(HttpStatusCode.Forbidden, await _h.GetAsync(nobody, "/api/ref/currencies", Ct));
    }

    [Fact]
    public async Task FR_ADM_LOC_03_S174d_a_rate_type_is_renamed_and_retired_and_a_retired_one_keeps_its_rates_and_takes_no_new_one()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (from, to) = (await NewCodeAsync(), await NewCodeAsync());
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(from, "G", 2, null), Ct);
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(to, "H", 2, null), Ct);
        var code = "bud_" + Guid.NewGuid().ToString("N")[..6];
        var type = (await _h.PostAsync(admin, "/api/ref/exchange-rate-types", new { code, name = new { en = "Budget" } }, Ct)).Json.GetProperty("id").GetGuid();
        object Rate(string date) => new { rateTypeId = type, fromCurrency = from, toCurrency = to, rateDate = date, rate = 2 };
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/exchange-rates", Rate("2026-01-01"), Ct));

        var path = "/api/ref/exchange-rate-types/" + type;
        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, path, new { name = new { en = "Budget 2026", ur = "بجٹ 2026" }, isActive = false }, Ct));
        var refused = await _h.PostAsync(admin, "/api/ref/exchange-rates", Rate("2026-01-02"), Ct);
        Expect(HttpStatusCode.BadRequest, refused);
        Assert.Contains("errors.org.rate_type_retired", refused.Body, StringComparison.Ordinal);
        using var imported = await ImportAsync(admin, $"rate_type,from,to,date,rate\n{code},{from},{to},2026-02-01,1.5\n");
        Assert.Equal(HttpStatusCode.BadRequest, imported.StatusCode);
        await using var owner = await _h.OwnerAsync(null, Ct);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from ref.exchange_rates where rate_type_id = $1", Ct, type));
        Assert.Equal("Budget 2026", await AccessHarness.ScalarAsync<string>(owner, "select name_i18n ->> 'en' from ref.exchange_rate_types where id = $1 and not is_active", Ct, type));
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from aud.change_log where entity_type = 'ref.exchange_rate_types' and entity_id = $1 and action = 'update'", Ct, type));

        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, path, new { name = new { en = "Budget 2026" }, isActive = true }, Ct));
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/exchange-rates", Rate("2026-01-02"), Ct));
        Expect(HttpStatusCode.BadRequest, await _h.PutAsync(admin, path, new { name = new { ur = "x" }, isActive = true }, Ct));
        Expect(HttpStatusCode.NotFound, await _h.PutAsync(admin, "/api/ref/exchange-rate-types/" + Guid.NewGuid(), new { name = new { en = "x" }, isActive = true }, Ct));
        var clerk = await _h.UserAsync(Ct, null, "business_user");
        Expect(HttpStatusCode.Forbidden, await _h.PutAsync(clerk, path, new { name = new { en = "x" }, isActive = true }, Ct));
    }

    private static readonly string[] RateDays = ["2026-03-02", "2026-03-04", "2026-03-10"];
    private static readonly int[] MondayToFriday = [5, 1, 2, 3, 4];

    [Fact]
    public async Task FR_ADM_LOC_03_S174d_the_gap_report_lists_the_expected_days_without_a_rate_and_leaves_an_unset_type_unchecked()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (from, to) = (await NewCodeAsync(), await NewCodeAsync());
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(from, "J", 2, null), Ct);
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(to, "K", 2, null), Ct);
        var type = (await _h.PostAsync(admin, "/api/ref/exchange-rate-types", new { code = "gap_" + Guid.NewGuid().ToString("N")[..6], name = new { en = "Daily" } }, Ct)).Json.GetProperty("id").GetGuid();
        foreach (var day in RateDays)
        {
            Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/exchange-rates", new { rateTypeId = type, fromCurrency = from, toCurrency = to, rateDate = day, rate = 2 }, Ct));
        }

        var report = $"/api/ref/exchange-rate-gaps?rateTypeId={type}&from=2026-03-01&to=2026-03-10";
        var unset = (await _h.GetAsync(admin, report, Ct)).Json.GetProperty("types")[0];
        Assert.False(unset.GetProperty("checked").GetBoolean());
        Assert.Empty(unset.GetProperty("pairs").EnumerateArray());

        // Monday to Friday; Thursday 5 March is a public holiday, Friday 6 March an optional one (an ordinary day for most, so a rate is expected).
        await using var owner = await _h.OwnerAsync(null, Ct);
        var calendar = Guid.CreateVersion7();
        await AccessHarness.ExecAsync(owner, "insert into ref.calendars (id, code, name_i18n, source, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Bank days\"}', 'tenant', true, now(), $3, now(), $3)", Ct, calendar, "cal" + calendar.ToString("N")[^8..], admin);
        await AccessHarness.ExecAsync(owner, "insert into ref.holidays (id, calendar_id, holiday_date, name_i18n, kind, is_tentative, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), $1, '2026-03-05', '{\"en\":\"A\"}', 'public', false, now(), $2, now(), $2), (gen_random_uuid(), $1, '2026-03-06', '{\"en\":\"B\"}', 'optional', false, now(), $2, now(), $2)", Ct, calendar, admin);
        var path = "/api/ref/exchange-rate-types/" + type;
        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, path, new { name = new { en = "Daily" }, isActive = true, expectedInterval = "working_day", expectedWeekdays = MondayToFriday, calendarId = calendar }, Ct));
        var pair = (await _h.GetAsync(admin, report, Ct)).Json.GetProperty("types")[0].GetProperty("pairs")[0];
        Assert.Equal((from, to, 6, 3), (pair.GetProperty("fromCurrency").GetString(), pair.GetProperty("toCurrency").GetString(), pair.GetProperty("expected").GetInt32(), pair.GetProperty("missing").GetInt32()));
        Assert.Equal(["2026-03-03/2026-03-03", "2026-03-06/2026-03-09"], pair.GetProperty("gaps").EnumerateArray().Select(g => g.GetProperty("from").GetString() + "/" + g.GetProperty("to").GetString()));

        foreach (var bad in new object[]
        {
            new { name = new { en = "x" }, isActive = true, expectedInterval = "weekly" },
            new { name = new { en = "x" }, isActive = true, expectedInterval = "working_day" },
            new { name = new { en = "x" }, isActive = true, expectedInterval = "working_day", expectedWeekdays = new[] { 8 }, calendarId = calendar },
            new { name = new { en = "x" }, isActive = true, expectedInterval = "working_day", expectedWeekdays = new[] { 1 }, calendarId = Guid.NewGuid() },
            new { name = new { en = "x" }, isActive = true, expectedInterval = "day", calendarId = calendar },
        })
        {
            Assert.Contains("errors.org.rate_expected_invalid", (await _h.PutAsync(admin, path, bad, Ct)).Body, StringComparison.Ordinal);
        }

        Assert.Contains("errors.org.rate_gap_period", (await _h.GetAsync(admin, "/api/ref/exchange-rate-gaps?from=2026-03-02&to=2026-03-01", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.org.rate_gap_period", (await _h.GetAsync(admin, "/api/ref/exchange-rate-gaps?from=2025-01-01&to=2026-03-01", Ct)).Body, StringComparison.Ordinal);
        Expect(HttpStatusCode.NotFound, await _h.GetAsync(admin, $"/api/ref/exchange-rate-gaps?rateTypeId={Guid.NewGuid()}&from=2026-03-01&to=2026-03-02", Ct));
        Expect(HttpStatusCode.Forbidden, await _h.GetAsync(await _h.UserAsync(Ct), report, Ct));
    }

    [Fact]
    public async Task FR_KRN_LOC_04_S174c_an_import_writes_every_row_or_none()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (from, to) = (await NewCodeAsync(), await NewCodeAsync());
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(from, "D", 2, null), Ct);
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(to, "E", 2, null), Ct);
        var code = "avg_" + Guid.NewGuid().ToString("N")[..6];
        var type = (await _h.PostAsync(admin, "/api/ref/exchange-rate-types", new { code, name = new { en = "Average" } }, Ct)).Json.GetProperty("id").GetGuid();
        await using var owner = await _h.OwnerAsync(null, Ct);
        Task<long> Rows() => AccessHarness.ScalarAsync<long>(owner, "select count(*) from ref.exchange_rates where rate_type_id = $1", Ct, type);

        using var bad = await ImportAsync(admin, $"rate_type,from,to,date,rate\n{code},{from},{to},2026-02-01,1.5\n{code},{from},{from},2026-02-02,2\nnone,{from},{to},2026-02-03,2\n");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problems = JsonDocument.Parse(await bad.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("row").GetInt32()).ToList();
        Assert.Equal([3, 4], problems);
        Assert.Equal(0L, await Rows());

        using var good = await ImportAsync(admin, $"rate_type,from,to,date,rate\n{code},{from},{to},2026-02-01,1.5\n{code},{from},{to},2026-02-02,1.6\n");
        Assert.True(good.StatusCode == HttpStatusCode.OK, await good.Content.ReadAsStringAsync(Ct));
        Assert.Equal(2L, await Rows());
    }

    [Fact]
    public async Task FR_ADM_LOC_03_N4_the_gap_report_ends_with_the_customers_own_day()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (from, to) = (await NewCodeAsync(), await NewCodeAsync());
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(from, "J", 2, null), Ct);
        await _h.PostAsync(admin, "/api/ref/currencies", Currency(to, "K", 2, null), Ct);
        var type = (await _h.PostAsync(admin, "/api/ref/exchange-rate-types", new { code = "day_" + Guid.NewGuid().ToString("N")[..6], name = new { en = "Daily" } }, Ct)).Json.GetProperty("id").GetGuid();
        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, "/api/ref/exchange-rate-types/" + type, new { name = new { en = "Daily" }, isActive = true, expectedInterval = "day" }, Ct));
        var midnight = new DateTimeOffset(_h.Clock.UtcNow.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var day = DateOnly.FromDateTime(midnight.UtcDateTime);
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/ref/exchange-rates", new { rateTypeId = type, fromCurrency = from, toCurrency = to, rateDate = day.AddDays(-1), rate = 2 }, Ct));
        async Task<int> ExpectedAsync(TimeSpan utcTime)
        {
            _h.Clock.Advance(midnight + utcTime - _h.Clock.UtcNow);
            var admin2 = await _h.UserAsync(Ct, null, "tenant_admin");
            var report = await _h.GetAsync(admin2, $"/api/ref/exchange-rate-gaps?rateTypeId={type}&from={day:yyyy-MM-dd}&to={day.AddDays(5):yyyy-MM-dd}", Ct);
            Expect(HttpStatusCode.OK, report);
            return report.Json.GetProperty("types")[0].GetProperty("pairs")[0].GetProperty("expected").GetInt32();
        }

        Assert.Equal(1, await ExpectedAsync(TimeSpan.FromHours(18.5))); // 23:30 in Karachi: still that day
        Assert.Equal(2, await ExpectedAsync(TimeSpan.FromHours(19.5))); // 00:30 there: the next day has begun, five hours before it does in UTC
    }
}
