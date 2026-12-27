using System.Net;
using System.Text.Json;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Privacy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Privacy;

/// <summary>
/// S1.93 (CR-219, R-2844; GHR-05, FR-HRM-PRV-04, BR-14): a privacy request answers the same for a person who is a party to an employee-relations case and for one who is not, but for the neutral reason their
/// identity waits; also in plans stored before, in the change log and in the exports. Periods are fictional (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PrivacyConfidentialTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Requests = "/api/hrm/privacy-requests";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> LeaverAsync(SettlementRig r, bool party)
    {
        var (employment, user) = await r.HireAsync(r.LastMonth.AddYears(-2), 40_000m);
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $1 where id = $2", Ct, r.Today.AddDays(-400), employment);
        await _h.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, user);
        if (party)
        {
            await _h.RowAsync("hrm.cases", r.Company, new Dictionary<string, object?> { ["respondent_employment_id"] = employment, ["complainant_employment_id"] = null, ["status"] = "open", ["purged_at"] = null }, Ct);
        }

        return await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
    }

    private async Task<Dictionary<string, JsonElement>> PreviewAsync(SettlementRig r, Guid person)
    {
        var answer = await _h.PostAsync(r.Hr, "/api/hrm/privacy/preview", new { personId = person }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("category").GetString()!);
    }

    [Fact]
    public async Task S193_GHR_05_BR_14_a_privacy_request_tells_neither_that_a_person_has_a_case_nor_how_many()
    {
        Assert.Equal(PrivacyPlanText.Confidential, HrmPersonalData.CategoryList.Where(c => c.Confidential).Select(c => c.Code)); // the reader of stored plans knows every such category
        var r = await SettlementRig.CreateAsync(_h, fx);
        foreach (var category in new[] { "contact", "identity", "payroll", "employment", "time", "cases" })
        {
            await r.SettingAsync("hrm.privacy.retention." + category, 6);
        }

        var (party, other) = (await LeaverAsync(r, party: true), await LeaverAsync(r, party: false));
        var (withCase, without) = (await PreviewAsync(r, party), await PreviewAsync(r, other));

        // The kind of data is listed for everybody in the same words, without a number.
        Assert.Equal(without["cases"].GetRawText(), withCase["cases"].GetRawText());
        Assert.Equal(("kept", JsonValueKind.Null), (withCase["cases"].GetProperty("outcome").GetString(), withCase["cases"].GetProperty("records").ValueKind));
        var identity = withCase["identity"];
        Assert.Equal(("refused", "privacy.refused.kept_records_retention"), (identity.GetProperty("outcome").GetString(), identity.GetProperty("reason").GetString()));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (identity.GetProperty("until").ValueKind, identity.GetProperty("retainUntil").ValueKind));
        Assert.Equal("allowed", without["identity"].GetProperty("outcome").GetString());

        // Asked for and stored: the answer, the record, the list and the row itself say no more.
        var erase = await _h.PostAsync(r.Hr, Requests, new { kind = "erasure", personId = party, reason = "TEST asked to be forgotten" }, Ct);
        Assert.True(erase.Status is HttpStatusCode.Created or HttpStatusCode.Conflict, erase.Body);
        Assert.DoesNotContain("case_open", erase.Body, StringComparison.Ordinal);
        var copies = new List<Guid>();
        foreach (var person in new[] { party, other })
        {
            var copy = await _h.PostAsync(r.Hr, Requests, new { kind = "access", personId = person, reason = "TEST a copy" }, Ct);
            Assert.True(copy.Status == HttpStatusCode.Created, copy.Body);
            Assert.Equal("""[{"category":"cases","records":null}]""", JsonSerializer.Serialize(Holdings(copy.Json.GetProperty("plan")).Where(x => x.GetProperty("category").GetString() == "cases")));
            copies.Add(copy.Json.GetProperty("id").GetGuid());
        }

        // Plans and outcomes stored before S1.93 are read the same way, in the record, the list and the export of the list; the change log does not show them.
        await _h.ExecAsync("""
            update hrm.privacy_requests set
              plan = jsonb_set(plan, '{subjects,0,holdings}', '[{"category":"contact","records":2},{"category":"cases","records":7}]'),
              outcome = '{"subjects":[{"refused":[{"category":"identity","action":"anonymise","outcome":"refused","records":1,"reason":"privacy.refused.case_open","retainUntil":"2030-01-01","warnings":[],"until":null},
                                                  {"category":"account","action":"anonymise","outcome":"refused","records":1,"reason":"privacy.refused.retention_not_set","retainUntil":null,"warnings":[],"until":"cases"},
                                                  {"category":"payroll","action":"keep","outcome":"kept","records":5,"reason":"privacy.keep.payroll","retainUntil":null,"warnings":[],"until":null}]}]}',
              row_version = row_version + 1
            where id = $1
            """, Ct, copies[0]);
        await _h.ExecAsync("""
            update hrm.privacy_requests set plan = jsonb_set(plan, '{subjects,0,holdings}', '[{"category":"contact","records":2}]'), row_version = row_version + 1 where id = $1
            """, Ct, copies[1]);
        var old = await _h.GetAsync(r.Hr, $"{Requests}/{copies[0]}", Ct);
        Assert.True(old.Status == HttpStatusCode.OK, old.Body);
        var never = await _h.GetAsync(r.Hr, $"{Requests}/{copies[1]}", Ct);
        Assert.Equal(JsonSerializer.Serialize(Holdings(never.Json.GetProperty("plan"))), JsonSerializer.Serialize(Holdings(old.Json.GetProperty("plan"))));
        var refused = old.Json.GetProperty("outcome").GetProperty("subjects")[0].GetProperty("refused").EnumerateArray().ToList();
        Assert.Equal(["privacy.refused.kept_records_retention", "privacy.refused.kept_records_retention", "privacy.keep.payroll"], refused.Select(i => i.GetProperty("reason").GetString()));
        Assert.All(refused, i => Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (i.GetProperty("until").ValueKind, i.GetProperty("retainUntil").ValueKind)));
        Assert.Equal(5, refused[2].GetProperty("records").GetInt32());
        var list = await _h.GetAsync(r.Hr, $"{Requests}?companyId={r.Company}&limit=100", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var history = await _h.GetAsync(auditor, $"/api/aud/history/hrm.privacy_requests/{copies[0]}", Ct);
        Assert.True(history.Status == HttpStatusCode.OK, history.Body);
        foreach (var body in new[] { old.Body, list.Body, history.Body })
        {
            Assert.DoesNotContain("case_open", body, StringComparison.Ordinal);
            Assert.DoesNotContain("\"records\":7", body, StringComparison.Ordinal);
            Assert.DoesNotContain("\"until\":\"cases\"", body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("holdings", history.Body, StringComparison.Ordinal);

        // The person's own data file reads the rows as they are stored (review of S1.93, R-2852): the same there.
        var file = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(x => x.ModuleCode == "hrm").ExportAsync(new PersonalDataSubject(party, [], [], r.Hr), Ct));
        var own = file.Tables.Single(t => t.Table == "hrm.privacy_requests").Rows.Single(x => x["id"]!.GetValue<string>() == copies[0].ToString()).ToJsonString();
        Assert.Contains("privacy.refused.kept_records_retention", own, StringComparison.Ordinal);
        Assert.DoesNotContain("case_open", own, StringComparison.Ordinal);
        Assert.DoesNotContain("\"records\":7", own, StringComparison.Ordinal);
        Assert.DoesNotContain("\"until\":\"cases\"", own, StringComparison.Ordinal);
    }

    [Fact]
    public void S193_GHR_05_BR_14_the_summary_that_hr_can_open_is_the_same_with_and_without_a_case_and_the_persons_own_file_holds_it()
    {
        PersonalDataTable Table(string name, string category) => new(name, category, [new System.Text.Json.Nodes.JsonObject { ["case_no"] = "TEST-7" }], new Dictionary<string, string>(StringComparer.Ordinal), false);
        var subject = new PrivacySubject(new Person { PersonNo = "P-1", FirstName = "TEST" }, [], new PersonalDataSubject(Guid.NewGuid(), [], [], Guid.NewGuid()));
        var request = new PrivacyRequest { RequestNo = "PRV-TEST" };
        IReadOnlyList<PersonalDataSection> Sections(params PersonalDataTable[] tables) => [new PersonalDataSection("hrm", tables)];
        var with = Sections(Table("hrm.person_contacts", "contact"), Table("hrm.cases", "cases"));
        var without = Sections(Table("hrm.person_contacts", "contact"));
        foreach (var language in new[] { "en", "ur" })
        {
            var summary = PrivacyExporter.Html(request, subject, with, [], language, new DateOnly(2030, 1, 31));
            Assert.Equal(PrivacyExporter.Html(request, subject, without, [], language, new DateOnly(2030, 1, 31)), summary);
            Assert.Contains("hrm.person_contacts", summary, StringComparison.Ordinal);
        }

        Assert.Contains("TEST-7", System.Text.Encoding.UTF8.GetString(PrivacyExporter.Json(request, subject, Sections(Table("hrm.cases", "cases")), [], DateTimeOffset.UnixEpoch, new DateOnly(2030, 1, 31))), StringComparison.Ordinal);
    }

    private static List<JsonElement> Holdings(JsonElement plan) => [.. plan.GetProperty("subjects")[0].GetProperty("holdings").EnumerateArray()];
}
