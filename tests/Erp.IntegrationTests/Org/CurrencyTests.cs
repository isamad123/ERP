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
}
