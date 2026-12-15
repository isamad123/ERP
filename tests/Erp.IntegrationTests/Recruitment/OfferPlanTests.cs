#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The per-application candidate field plan on the reads that show a candidate beside an offer (slice S1.66d; review S1.66c M2, R-1317): a role that masks candidate personal fields sees the
/// candidate's name masked in the offers list and the hire prefill, offers no masked contact to the hire form, and logs only what it was shown.
/// </summary>
public sealed partial class OfferTests
{
    [Fact]
    public async Task FR_HRM_REC_04_R_611_the_offers_list_and_the_hire_prefill_follow_the_candidate_field_plan_of_the_application()
    {
        var (c, offer) = await CountersignedAsync();
        string[] reads = ["hrm.offers.read", "hrm.offers.hire", "hrm.applications.read", "hrm.applications.manage", "hrm.candidates.read"];
        var masked = await _h.UserAsync(Ct);
        await _h.AssignAsync(masked, await _h.RoleAsync(Ct, reads, [("*", "all")], [("hrm.candidates", "class:personal", "masked")]), null, _h.Today.AddDays(-1), null, Ct);
        var open = await _h.UserAsync(Ct);
        await _h.AssignAsync(open, await _h.RoleAsync(Ct, reads, [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);

        string NameOf(System.Text.Json.JsonElement list) => list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == offer).GetProperty("candidateName").GetString() ?? string.Empty;
        Assert.Equal("Ayesha Khan", NameOf((await _h.GetAsync(open, $"{Staff}/offers?applicationId={c.Application}", Ct)).Json));
        var hidden = NameOf((await _h.GetAsync(masked, $"{Staff}/offers?applicationId={c.Application}", Ct)).Json);
        Assert.NotEqual("Ayesha Khan", hidden);
        Assert.DoesNotContain("Ayesha", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("Khan", hidden, StringComparison.Ordinal);

        // The hire prefill: the open role gets the candidate's contacts to fill the hire form, the masked role gets no contact and no readable name.
        var full = await _h.GetAsync(open, $"{Staff}/offers/{offer}/hire", Ct);
        Assert.True(full.Status == HttpStatusCode.OK, full.Body);
        Assert.Equal("Ayesha", full.Json.GetProperty("hire").GetProperty("person").GetProperty("firstName").GetString());
        Assert.Contains(c.Email, full.Body, StringComparison.Ordinal);
        var veiled = await _h.GetAsync(masked, $"{Staff}/offers/{offer}/hire", Ct);
        Assert.True(veiled.Status == HttpStatusCode.OK, veiled.Body);
        Assert.NotEqual("Ayesha", veiled.Json.GetProperty("hire").GetProperty("person").GetProperty("firstName").GetString());
        Assert.Equal(0, veiled.Json.GetProperty("hire").GetProperty("contacts").GetArrayLength());
        Assert.DoesNotContain(c.Email, veiled.Body, StringComparison.Ordinal);
    }
}
