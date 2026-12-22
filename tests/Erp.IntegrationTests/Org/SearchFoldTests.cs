using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Org;

/// <summary>Arabic and Urdu search folding (slice S1.74c, FR-KRN-LOC-08, R-1710): the database and the typed text are folded the same way.</summary>
[Collection(TenancyGroup.Name)]
public sealed class SearchFoldTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_KRN_LOC_08_S174c_the_database_function_folds_every_arabic_character_as_the_typed_text_is_folded()
    {
        var all = new StringBuilder("Karachi 2026 _%\\ ");
        for (var c = '\u0600'; c <= '\u06FF'; c++)
        {
            all.Append(c);
        }

        all.Append("\u200C\u200D\u0750\u08A0");
        var text = all.ToString();
        await using var owner = await _h.OwnerAsync(null, Ct);
        Assert.Equal(ListSearch.Fold(text), await AccessHarness.ScalarAsync<string>(owner, "select meta.search_fold($1)", Ct, text));
        Assert.Equal("کراچی 12", ListSearch.Fold("كَراچـي ۱٢"));
    }

    [Fact]
    public async Task FR_KRN_LOC_08_S174c_a_list_search_finds_a_name_written_with_arabic_letters_and_marks()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var code = "fold_" + Guid.NewGuid().ToString("N")[..8];
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            // Stored with Arabic kaf and yeh, a vowel mark and Urdu digits.
            await AccessHarness.ExecAsync(owner, """
                insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, is_active, created_at, created_by, updated_at, updated_by)
                select $1, $2, jsonb_build_object('en', 'Fold test', 'ur', $3::text), 'Fold test', country_code, base_currency_code, default_language, cost_center_model, 'active', true, now(), created_by, now(), created_by
                from org.companies where id = $4
                """, Ct, Guid.CreateVersion7(), code, "كَراچي ۴۲ کمپنی", await _h.DefaultCompanyAsync(Ct));
        }

        foreach (var search in new[] { "کراچی 42", "كراچي ٤٢", "کَراچی" })
        {
            var answer = await _h.GetAsync(admin, "/api/org/companies?search=" + Uri.EscapeDataString(search), Ct);
            Assert.True(answer.Status == System.Net.HttpStatusCode.OK, answer.Body);
            var codes = JsonDocument.Parse(answer.Body).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
            Assert.Contains(code, codes);
        }
    }
}
