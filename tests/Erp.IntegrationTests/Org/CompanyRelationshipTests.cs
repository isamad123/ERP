using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Org;

/// <summary>Ownership between legal entities (slice S1.74c, FR-KRN-ORG-07, R-1706): percentage, one parent a day, never a cycle, audited.</summary>
[Collection(TenancyGroup.Name)]
public sealed class CompanyRelationshipTests(TenancyFixture fx) : IAsyncLifetime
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

    private async Task<Guid> CompanyAsync()
    {
        var id = Guid.CreateVersion7();
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, is_active, created_at, created_by, updated_at, updated_by)
            select $1, $2, '{"en":"Test"}', 'Test', country_code, base_currency_code, default_language, cost_center_model, 'active', true, now(), created_by, now(), created_by
            from org.companies where id = $3
            """, Ct, id, "rel_" + id.ToString("N")[^10..], await _h.DefaultCompanyAsync(Ct));
        return id;
    }

    private static object Link(Guid parent, Guid subsidiary, decimal percent = 60m, string from = "2026-01-01", string? to = null) =>
        new { parentCompanyId = parent, subsidiaryCompanyId = subsidiary, ownershipPercent = percent, validFrom = from, validTo = to };

    [Fact]
    public async Task FR_KRN_ORG_07_S174c_links_are_dated_one_parent_a_day_never_a_cycle_and_audited()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var (a, b, c, d) = (await CompanyAsync(), await CompanyAsync(), await CompanyAsync(), await CompanyAsync());

        var created = await _h.PostAsync(admin, "/api/org/company-relationships", Link(a, b), Ct);
        Expect(HttpStatusCode.Created, created);
        var ab = System.Text.Json.JsonDocument.Parse(created.Body).RootElement.GetProperty("id").GetGuid();
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/org/company-relationships", Link(b, c, 100m), Ct));

        // A chain cannot close on itself, directly or through others; a company cannot own itself.
        foreach (var (parent, subsidiary) in new[] { (b, a), (c, a) })
        {
            var cycle = await _h.PostAsync(admin, "/api/org/company-relationships", Link(parent, subsidiary), Ct);
            Expect(HttpStatusCode.BadRequest, cycle);
            Assert.Contains("errors.org.relationship_cycle", cycle.Body, StringComparison.Ordinal);
        }

        Assert.Contains("errors.org.relationship_same", (await _h.PostAsync(admin, "/api/org/company-relationships", Link(d, d), Ct)).Body, StringComparison.Ordinal);
        foreach (var percent in new[] { 0m, 100.5m, 1.23456m })
        {
            Assert.Contains("errors.org.relationship_percent", (await _h.PostAsync(admin, "/api/org/company-relationships", Link(a, d, percent), Ct)).Body, StringComparison.Ordinal);
        }

        // One parent for a company on any day.
        var second = await _h.PostAsync(admin, "/api/org/company-relationships", Link(d, b, 10m, "2026-06-01"), Ct);
        Expect(HttpStatusCode.Conflict, second);
        Assert.Contains("errors.org.relationship_overlap", second.Body, StringComparison.Ordinal);

        // Ending the link frees the company from that day on; the end is the first day it no longer applies.
        Expect(HttpStatusCode.OK, await _h.PutAsync(admin, $"/api/org/company-relationships/{ab}", new { validTo = "2026-06-01", rowVersion = 1 }, Ct));
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/org/company-relationships", Link(d, b, 10m, "2026-06-01"), Ct));
        Expect(HttpStatusCode.Conflict, await _h.PutAsync(admin, $"/api/org/company-relationships/{ab}", new { ownershipPercent = 70, rowVersion = 1 }, Ct));

        // Before the change of parent A owned B, which owned C: C cannot own A in that time, but the new owner D can be owned by A.
        Assert.Contains("errors.org.relationship_cycle", (await _h.PostAsync(admin, "/api/org/company-relationships", Link(c, a, 5m, "2026-01-01", "2026-02-01"), Ct)).Body, StringComparison.Ordinal);
        Expect(HttpStatusCode.Created, await _h.PostAsync(admin, "/api/org/company-relationships", Link(c, a, 5m, "2026-07-01"), Ct));

        await using var owner = await _h.OwnerAsync(null, Ct);
        Assert.True(await AccessHarness.ScalarAsync<long>(owner, "select count(*) from aud.change_log where entity_type = 'org.company_relationships' and entity_id = $1", Ct, ab) >= 2);

        var clerk = await _h.UserAsync(Ct, null, "business_user");
        Expect(HttpStatusCode.Forbidden, await _h.PostAsync(clerk, "/api/org/company-relationships", Link(a, d), Ct));
    }
}
