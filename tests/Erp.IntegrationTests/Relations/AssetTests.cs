#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// Asset custody, bookable resources, consumables and the clearance source through the real API, access engine and PostgreSQL (slice S1.72d; FR-HRM-AST-01 to -06): the register
/// with its sealed serial and logged value, issue, acknowledgement and return, an asset still out blocking clearance (and nothing deducted), bookings that never overlap and
/// consumable cycles.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AssetTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/hrm/assets";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForTenantAsync(fx, "ast");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private async Task<Guid> MadeAsync(Guid user, string path, object body)
    {
        var made = await _h.PostAsync(user, Base + path, body, Ct);
        Assert.True(made.Status is HttpStatusCode.Created or HttpStatusCode.OK, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<(ReportOrg Org, Guid Hr, Guid Employment, Guid User, Guid Type)> RigAsync(string kind = "asset", bool ack = true)
    {
        ReportOrg.AvoidMidnight(_h);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, user) = await org.HireAsync("employee");
        var type = await MadeAsync(org.Approver, "/types", new { companyId = org.Company, code = "t" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Laptop", ur = "لیپ ٹاپ" }, kind, requiresAck = ack });
        return (org, org.Approver, employment, user, type);
    }

    [Trait("Requirement", "FR-HRM-AST-01")]
    [Fact]
    public async Task FR_HRM_AST_01_an_asset_is_registered_with_a_sealed_serial_and_its_value_is_read_only_by_those_who_may()
    {
        var (org, hr, _, user, type) = await RigAsync();
        var id = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "LT-001", serial = "SN-SECRET-123", condition = "new", recoveryValue = 1500.25m });
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.assets where id = $1 and position(convert_to('SN-SECRET', 'UTF8') in serial) > 0", id));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, Base, new { companyId = org.Company, assetTypeId = type, tag = "LT-001" }, Ct)).Status);

        var shown = await _h.GetAsync(hr, $"{Base}/{id}", Ct);
        Assert.Equal("SN-SECRET-123", shown.Json.GetProperty("asset").GetProperty("serial").GetString());
        Assert.Equal("1500.2500", shown.Json.GetProperty("asset").GetProperty("recoveryValue").GetString());
        Assert.True(await CountAsync("select count(*) from aud.access_log where entity_type = 'hrm.assets'") >= 1);

        // An employee has no part of the register at all.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Base}/{id}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, Base, new { companyId = org.Company, assetTypeId = type, tag = "X" }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-AST-01")]
    [Fact]
    public async Task R2602_FR_KRN_IAM_12_the_HR_administrator_of_another_company_keeps_no_assets_here()
    {
        var (org, hr, employment, _, type) = await RigAsync();
        var asset = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "LT-100", condition = "good" });
        var issue = await MadeAsync(hr, $"/{asset}/issue", new { employmentId = employment });
        var stock = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "LT-101", condition = "good" });
        var other = await _h.UserAsync(Ct);
        await _h.AssignAsync(other, await _h.RoleIdAsync("hr_admin", Ct), await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        foreach (var (path, body) in new (string, object)[]
        {
            ("/types", new { companyId = org.Company, code = "x1", name = new { en = "X", ur = "X" }, kind = "asset" }), ($"/types/{type}/retire", new { }), ("", new { companyId = org.Company, assetTypeId = type, tag = "LT-102" }),
            ($"/{stock}/retire", new { }), ($"/{stock}/issue", new { employmentId = employment }), ($"/issues/{issue}/return", new { condition = "good" }), ($"/issues/{issue}/lost", new { }),
        })
        {
            var answer = await _h.PostAsync(other, Base + path, body, Ct);
            Assert.True(answer.Status == HttpStatusCode.NotFound, $"{path}: {answer.Status} {answer.Body}");
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(other, $"{Base}/{stock}", new { condition = "poor" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"{Base}/{asset}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"{Base}/employments/{employment}", Ct)).Status);
        Assert.Equal(0, (await _h.GetAsync(other, $"{Base}?companyId={org.Company}", Ct)).Json.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/issues/{issue}/return", new { condition = "good" }, Ct)).Status); // the company's own HR does it
    }

    [Trait("Requirement", "FR-HRM-AST-06")]
    [Fact]
    public async Task S171c_review_L5_a_return_request_is_heard_by_HR_when_the_person_who_issued_the_item_is_gone_and_never_by_the_asker()
    {
        var (org, hr, _, _, type) = await RigAsync();
        var (employment, user) = await org.HireAsync("hr_admin"); // HR staff hold items too
        var asset = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "LT-009", condition = "good" });
        var issue = await MadeAsync(hr, $"/{asset}/issue", new { employmentId = employment });
        await _h.ExecAsync("update hrm.asset_issues set issued_by = $1 where id = $2", Ct, Guid.NewGuid(), issue); // somebody who can no longer be told
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/{issue}/return-request", new { }, Ct)).Status);
        await using var rig = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<Kernel.Infrastructure.Jobs.EventDispatcher>();
        for (var pass = 0; pass < 50 && (await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count > 0; pass++)
        {
        }

        const string Told = "select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'hrm.asset.return_requested' and link = '/assets/' || $2::text"; // S1.89b, R-2711: the asset's own page
        Assert.Equal(1L, await _h.ScalarAsync<long>(Told, Ct, org.Approver, asset));
        Assert.Equal(0L, await _h.ScalarAsync<long>(Told, Ct, user, asset));
    }

    [Trait("Requirement", "FR-HRM-AST-02")]
    [Trait("Requirement", "FR-HRM-AST-06")]
    [Fact]
    public async Task FR_HRM_AST_02_an_asset_is_issued_acknowledged_returned_and_its_history_is_kept()
    {
        var (org, hr, employment, user, type) = await RigAsync();
        var asset = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "LT-002", condition = "good" });
        var issue = await MadeAsync(hr, $"/{asset}/issue", new { employmentId = employment });
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.asset.issued' and aggregate_id = $1 and payload->>'user_id' = $2::text and payload::text not like '%LT-002%'", issue, user));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Base}/{asset}/issue", new { employmentId = employment }, Ct)).Status); // already out

        // Only the holder acknowledges, once.
        var (_, other) = await org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other, $"{Base}/my/{issue}/acknowledge", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/{issue}/acknowledge", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(user, $"{Base}/my/{issue}/acknowledge", new { }, Ct)).Status);
        Assert.Contains("LT-002", (await _h.GetAsync(user, Base + "/my", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain("LT-002", (await _h.GetAsync(other, Base + "/my", Ct)).Body, StringComparison.Ordinal);

        // S1.71c (AST-06): only the holder asks to give it back, once; it records the wish and tells who issued it, and the asset stays out until HR takes it back.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other, $"{Base}/my/{issue}/return-request", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(user, $"{Base}/my/{issue}/return-request", new { note = new string('x', 501) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/{issue}/return-request", new { note = "TEST-NOTE I have two" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(user, $"{Base}/my/{issue}/return-request", new { }, Ct)).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.outbox_messages where event_type = 'hrm.asset.return_requested' and aggregate_id = $1 and payload->>'user_id' = $2::text and payload::text not like '%TEST-NOTE%' and payload::text not like '%LT-002%'", issue, hr));
        Assert.Equal("issued", await _h.ScalarAsync<string>("select status from hrm.assets where id = $1", Ct, asset));
        Assert.Contains("TEST-NOTE", (await _h.GetAsync(hr, $"{Base}/{asset}", Ct)).Body, StringComparison.Ordinal);

        // The return records the condition; the asset is in stock again; a second return is refused; the history lists the issue.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(hr, $"{Base}/issues/{issue}/return", new { condition = "broken" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/issues/{issue}/return", new { condition = "fair", note = "scratched" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Base}/issues/{issue}/return", new { condition = "fair" }, Ct)).Status);
        Assert.Equal("in_stock", await _h.ScalarAsync<string>("select status from hrm.assets where id = $1", Ct, asset));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.asset_returns where asset_issue_id = $1", issue));
        var history = await _h.GetAsync(hr, $"{Base}/{asset}", Ct);
        Assert.Equal(1, history.Json.GetProperty("history").GetArrayLength());
        Assert.Equal("scratched", history.Json.GetProperty("history")[0].GetProperty("returnNote").GetString()); // S1.89b
    }

    [Trait("Requirement", "FR-HRM-AST-01")]
    [Fact]
    public async Task S189b_FR_HRM_AST_01_the_register_says_who_has_each_asset_and_finds_those_that_wait_for_somebody()
    {
        var (org, hr, employment, user, type) = await RigAsync();
        async Task<Guid> OutAsync(string tag, DateOnly? due = null)
        {
            var id = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag, condition = "good" });
            return await MadeAsync(hr, $"/{id}/issue", new { employmentId = employment, expectedReturnOn = due });
        }

        async Task<string> FoundAsync(string waiting)
        {
            var page = await _h.GetAsync(hr, $"{Base}?companyId={org.Company}&waiting={waiting}", Ct);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Equal(page.Json.GetProperty("assets").GetArrayLength(), page.Json.GetProperty("total").GetInt32());
            return string.Join(',', page.Json.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("tag").GetString()));
        }

        await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "W-1-STOCK", condition = "good" });
        await OutAsync("W-2-NEW");
        var confirmed = await OutAsync("W-3-ASKED");
        var late = await OutAsync("W-4-LATE", DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(5));
        foreach (var issue in new[] { confirmed, late })
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/{issue}/acknowledge", new { }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/{confirmed}/return-request", new { }, Ct)).Status);
        await _h.ExecAsync("update hrm.asset_issues set issued_on = issued_on - 20, expected_return_on = issued_on - 10 where id = $1", Ct, late);

        Assert.Equal("W-2-NEW", await FoundAsync("unconfirmed"));
        Assert.Equal("W-3-ASKED", await FoundAsync("return_asked"));
        Assert.Equal("W-4-LATE", await FoundAsync("overdue"));
        Assert.Equal("", await FoundAsync("nonsense"));

        // Who has it: the employee number and dates of the open issue, no name; what is in stock has nobody.
        var all = await _h.GetAsync(hr, $"{Base}?companyId={org.Company}", Ct);
        Assert.Equal(4, all.Json.GetProperty("total").GetInt32());
        var holders = all.Json.GetProperty("holders").EnumerateArray().ToList();
        Assert.Equal(3, holders.Count);
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);
        Assert.All(holders, h => Assert.Equal(number, h.GetProperty("employeeNo").GetString()));
        Assert.All(holders, h => Assert.False(h.TryGetProperty("name", out _)));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Base}?companyId={org.Company}&waiting=overdue", Ct)).Status); // the holder never reads the register
    }

    [Trait("Requirement", "FR-HRM-AST-01")]
    [Fact]
    public async Task S189b_R2602_FR_KRN_IAM_12_who_has_an_asset_what_waits_and_the_note_of_a_return_are_not_shown_to_somebody_whose_right_is_for_another_company()
    {
        var (org, hr, employment, user, type) = await RigAsync();
        var back = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "E-1-BACK", condition = "good" });
        var first = await MadeAsync(hr, $"/{back}/issue", new { employmentId = employment });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{Base}/issues/{first}/return", new { condition = "fair", note = "TEST scratched lid" }, Ct)).Status);
        var outside = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "E-2-OUT", condition = "good" });
        var second = await MadeAsync(hr, $"/{outside}/issue", new { employmentId = employment }); // waits for all three: not confirmed, asked back, late
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/my/{second}/return-request", new { }, Ct)).Status);
        await _h.ExecAsync("update hrm.asset_issues set issued_on = issued_on - 20, expected_return_on = issued_on - 10 where id = $1", Ct, second);
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);

        // Every right of the register, for a company of their own only; there it works.
        var elsewhere = await _h.UserAsync(Ct);
        var theirs = await _h.CompanyAsync(Ct);
        await _h.GiveAsync(elsewhere, theirs, Ct, "hrm.assets.manage", "hrm.assets.issue", "hrm.assets.read_value");
        var kind = await MadeAsync(elsewhere, "/types", new { companyId = theirs, code = "laptop", name = new { en = "Laptop", ur = "Laptop" }, kind = "asset", requiresAck = true });
        await MadeAsync(elsewhere, "", new { companyId = theirs, assetTypeId = kind, tag = "THEIRS-1", condition = "good" });
        Assert.Equal(1, (await _h.GetAsync(elsewhere, $"{Base}?companyId={theirs}", Ct)).Json.GetProperty("total").GetInt32());

        foreach (var query in new[] { "", "&waiting=unconfirmed", "&waiting=return_asked", "&waiting=overdue" })
        {
            var own = await _h.GetAsync(hr, $"{Base}?companyId={org.Company}{query}", Ct);
            Assert.Equal("E-2-OUT", own.Json.GetProperty("assets").EnumerateArray().Last().GetProperty("tag").GetString()); // the company's own HR sees it
            Assert.Single(own.Json.GetProperty("holders").EnumerateArray());

            var answer = await _h.GetAsync(elsewhere, $"{Base}?companyId={org.Company}{query}", Ct);
            Assert.Equal(0, answer.Json.GetProperty("total").GetInt32());
            Assert.False(answer.Json.TryGetProperty("holders", out var holders) && holders.GetArrayLength() > 0, answer.Body);
            foreach (var secret in new[] { number, employment.ToString(), "E-2-OUT", "E-1-BACK" }) Assert.DoesNotContain(secret, answer.Body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("TEST scratched lid", (await _h.GetAsync(hr, $"{Base}/{back}", Ct)).Body, StringComparison.Ordinal);
        var one = await _h.GetAsync(elsewhere, $"{Base}/{back}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, one.Status);
        Assert.DoesNotContain("scratched", one.Body, StringComparison.Ordinal);
    }

    private static List<string> AmountLikeValues(System.Text.Json.JsonElement element)
    {
        var found = new List<string>();
        void Walk(System.Text.Json.JsonElement e)
        {
            switch (e.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Object:
                    foreach (var property in e.EnumerateObject())
                    {
                        if (property.Name.Contains("recovery", StringComparison.OrdinalIgnoreCase) || property.Name.Contains("amount", StringComparison.OrdinalIgnoreCase)) found.Add("property " + property.Name);
                        Walk(property.Value);
                    }

                    break;
                case System.Text.Json.JsonValueKind.Array:
                    foreach (var item in e.EnumerateArray()) Walk(item);
                    break;
                case System.Text.Json.JsonValueKind.Number:
                    if (e.GetDecimal() == 900m) found.Add("number " + e.GetRawText());
                    break;
                case System.Text.Json.JsonValueKind.String:
                    if (decimal.TryParse(e.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value) && value == 900m) found.Add("text " + e.GetString());
                    break;
            }
        }

        Walk(element);
        return found;
    }

    [Trait("Requirement", "FR-HRM-AST-02")]
    [Fact]
    public async Task FR_HRM_AST_02_an_unreturned_asset_blocks_clearance_and_nothing_is_deducted()
    {
        var (org, hr, employment, _, type) = await RigAsync();
        var asset = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "LT-003", condition = "good", recoveryValue = 900m });
        var issue = await MadeAsync(hr, $"/{asset}/issue", new { employmentId = employment });
        var out1 = await _h.GetAsync(hr, $"/api/hrm/employments/{employment}/clearance", Ct);
        Assert.True(out1.Status == HttpStatusCode.OK, out1.Body);
        Assert.Contains("asset_custody", out1.Body, StringComparison.Ordinal);
        Assert.Contains("LT-003", out1.Body, StringComparison.Ordinal);
        // No amount is shown: no number or text value of the answer is the recovery value, and no property is named for it (a substring test would hit a random id).
        using (var answer = System.Text.Json.JsonDocument.Parse(out1.Body))
            Assert.Empty(AmountLikeValues(answer.RootElement));
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.pay_inputs"));

        await _h.PostAsync(hr, $"{Base}/issues/{issue}/return", new { condition = "good" }, Ct);
        Assert.DoesNotContain("asset_custody", (await _h.GetAsync(hr, $"/api/hrm/employments/{employment}/clearance", Ct)).Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-AST-03")]
    [Fact]
    public async Task FR_HRM_AST_03_two_bookings_of_one_resource_never_overlap()
    {
        var (org, hr, _, user, type) = await RigAsync(kind: "resource", ack: false);
        var resource = await MadeAsync(hr, "/resources", new { companyId = org.Company, assetTypeId = type, code = "room1", name = new { en = "Room 1", ur = "کمرہ 1" } });
        var start = DateTimeOffset.UtcNow.AddDays(1);
        var first = await MadeAsync(user, $"/resources/{resource}/bookings", new { startsAt = start, endsAt = start.AddHours(2), purpose = "Meeting" });
        var (_, other) = await org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(other, $"{Base}/resources/{resource}/bookings", new { startsAt = start.AddHours(1), endsAt = start.AddHours(3) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(other, $"{Base}/resources/{resource}/bookings", new { startsAt = start.AddHours(2), endsAt = start.AddHours(3) }, Ct)).Status); // back to back is fine

        // Somebody else cannot cancel it; the owner can, and then the slot is free again.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other, $"{Base}/bookings/{first}/cancel", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"{Base}/bookings/{first}/cancel", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(other, $"{Base}/resources/{resource}/bookings", new { startsAt = start, endsAt = start.AddHours(1) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(user, $"{Base}/resources/{resource}/bookings", new { startsAt = start.AddDays(-3), endsAt = start.AddDays(-3).AddHours(1) }, Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-AST-04")]
    [Fact]
    public async Task FR_HRM_AST_04_a_consumable_is_issued_by_entitlement_and_the_next_one_waits_for_the_cycle()
    {
        var (org, hr, employment, user, type) = await RigAsync(kind: "consumable", ack: false);
        var employeeType = await _h.ScalarAsync<string>("select employee_type from hrm.employments where id = $1", Ct, employment);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Base}/consumables/issue", new { employmentId = employment, assetTypeId = type }, Ct)).Status); // no entitlement yet
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(hr, $"{Base}/entitlements", new { companyId = org.Company, assetTypeId = type, employeeType, quantity = 0, cycleMonths = 12 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"{Base}/entitlements", new { companyId = org.Company, assetTypeId = type, employeeType, quantity = 2, cycleMonths = 12 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(hr, $"{Base}/consumables/issue", new { employmentId = employment, assetTypeId = type, quantity = 3 }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, $"{Base}/consumables/issue", new { employmentId = employment, assetTypeId = type }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(hr, $"{Base}/consumables/issue", new { employmentId = employment, assetTypeId = type }, Ct)).Status); // not due for a year
        var mine = await _h.GetAsync(user, $"{Base}/consumables/{employment}", Ct);
        Assert.Equal(HttpStatusCode.OK, mine.Status);
        Assert.False(mine.Json[0].GetProperty("due").GetBoolean());

        // S1.99 (R-3046): an entitlement is taken back, whoever asks twice; what was handed out stays; setting it again switches it on.
        object Ended(string kind) => new { companyId = org.Company, assetTypeId = type, employeeType = kind, ended = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(user, $"{Base}/entitlements", Ended(employeeType), Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(hr, $"{Base}/entitlements", Ended("nobody"), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"{Base}/entitlements", Ended(employeeType), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"{Base}/entitlements", Ended(employeeType), Ct)).Status);
        Assert.Equal("retired", Assert.Single((await _h.GetAsync(hr, $"{Base}/entitlements?companyId={org.Company}", Ct)).Json.EnumerateArray()).GetProperty("status").GetString());
        Assert.Equal(0, (await _h.GetAsync(user, $"{Base}/consumables/{employment}", Ct)).Json.GetArrayLength());
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.consumable_issues where employment_id = $1", employment)); // other tests of this customer hand things out too
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"{Base}/entitlements", new { companyId = org.Company, assetTypeId = type, employeeType, quantity = 1, cycleMonths = 6 }, Ct)).Status);
        Assert.Equal("active", Assert.Single((await _h.GetAsync(hr, $"{Base}/entitlements?companyId={org.Company}", Ct)).Json.EnumerateArray()).GetProperty("status").GetString());
    }

    [Trait("Requirement", "FR-HRM-AST-04")]
    [Fact]
    public async Task FR_HRM_AST_04_S199_an_entitlement_somebody_else_changed_meanwhile_is_not_overwritten_unseen()
    {
        var (org, hr, employment, _, type) = await RigAsync(kind: "consumable", ack: false);
        var employeeType = await _h.ScalarAsync<string>("select employee_type from hrm.employments where id = $1", Ct, employment);
        Task<Answer> Set(int quantity, long? rowVersion, bool ended = false) => _h.PutAsync(hr, $"{Base}/entitlements", new { companyId = org.Company, assetTypeId = type, employeeType, quantity, cycleMonths = 12, ended, rowVersion }, Ct);
        async Task<(int Quantity, long Version, string? Status)> StandsAsync()
        {
            var row = Assert.Single((await _h.GetAsync(hr, $"{Base}/entitlements?companyId={org.Company}", Ct)).Json.EnumerateArray());
            return (row.GetProperty("quantity").GetInt32(), row.GetProperty("rowVersion").GetInt64(), row.GetProperty("status").GetString());
        }

        Assert.Equal(HttpStatusCode.OK, (await Set(2, 0)).Status); // 0: the person saw none, and there was none
        var second = await Set(9, 0); // somebody else sets the same one, having seen none either
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Contains("errors.data.concurrency", second.Body, StringComparison.Ordinal);
        var (_, read, _) = await StandsAsync();
        Assert.Equal(HttpStatusCode.OK, (await Set(3, read)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Set(9, read)).Status); // read before the change
        Assert.Equal(HttpStatusCode.Conflict, (await Set(1, read, ended: true)).Status);
        var (quantity, now, status) = await StandsAsync();
        Assert.Equal((3, "active"), (quantity, status));
        Assert.Equal(HttpStatusCode.OK, (await Set(1, now, ended: true)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Set(1, now, ended: true)).Status); // taken back already: nothing to overwrite
        Assert.Equal(HttpStatusCode.OK, (await Set(4, 0)).Status); // one that was taken back is set anew
        Assert.Equal(HttpStatusCode.OK, (await Set(5, null)).Status); // a caller that does not say what it read is served as before
        Assert.Equal((5, "active"), (await StandsAsync()) switch { var s => (s.Quantity, s.Status) });
    }

    [Trait("Requirement", "FR-HRM-AST-05")]
    [Fact]
    public async Task FR_HRM_AST_05_an_import_is_all_or_nothing_and_the_link_report_names_broken_links()
    {
        var (org, hr, _, _, type) = await RigAsync();
        var bad = await _h.PostAsync(hr, $"{Base}/import?companyId={org.Company}", new[] { new { assetTypeId = type, tag = "IM-1", condition = "good" }, new { assetTypeId = type, tag = "IM-1", condition = "good" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.assets where tag like 'IM-%'"));
        var ok = await _h.PostAsync(hr, $"{Base}/import?companyId={org.Company}", new object[] { new { assetTypeId = type, tag = "IM-1", serial = "S1", condition = "good", recoveryValue = 10m }, new { assetTypeId = type, tag = "IM-2", condition = "new" } }, Ct);
        Assert.Equal(HttpStatusCode.Created, ok.Status);
        Assert.Equal(2L, await CountAsync("select count(*) from hrm.assets where tag like 'IM-%'"));
        Assert.Equal(1, (await _h.GetAsync(hr, Base + "/migration-template", Ct)).Json.GetProperty("version").GetInt32());

        // A hand-made break (an asset marked issued with no open issue) is listed.
        await using (var c = await _h.OwnerAsync(ct: Ct))
        {
            await Recruitment.CareersSupport.ExecAsync(c, "update hrm.assets set status = 'issued' where tag = 'IM-2'", Ct);
        }

        var report = await _h.GetAsync(hr, $"{Base}/link-report?companyId={org.Company}", Ct);
        Assert.Contains("IM-2", report.Json.GetProperty("issuedWithoutIssue").GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>S1.93 (R-2850, review of S1.89b): both people read the asset before either writes; the second is refused in words, and nothing of theirs is written.</summary>
    [Trait("Requirement", "FR-HRM-AST-01")]
    [Fact]
    public async Task S193_R_2850_FR_HRM_AST_01_of_two_people_who_act_on_one_asset_at_once_the_second_gets_a_clear_refusal()
    {
        var (org, hr, employment, _, type) = await RigAsync(ack: false);
        var asset = await MadeAsync(hr, "", new { companyId = org.Company, assetTypeId = type, tag = "TW-" + Guid.NewGuid().ToString("N")[..6] });
        var given = await AtOnceAsync("hrm.assets", asset, () => _h.PostAsync(hr, $"{Base}/{asset}/issue", new { employmentId = employment }, Ct));
        Assert.Single(given, a => a.Status == HttpStatusCode.Created);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.asset.not_in_stock"), RefusedOf(given));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.asset_issues where asset_id = $1", asset));

        var issue = await _h.ScalarAsync<Guid>("select id from hrm.asset_issues where asset_id = $1", Ct, asset);
        var back = await AtOnceAsync("hrm.asset_issues", issue, () => _h.PostAsync(hr, $"{Base}/issues/{issue}/return", new { condition = "good" }, Ct));
        Assert.Single(back, a => a.Status == HttpStatusCode.OK);
        Assert.Equal((HttpStatusCode.Conflict, "errors.data.concurrency_conflict"), RefusedOf(back));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.asset_returns where asset_issue_id = $1", issue));
    }

    /// <summary>S1.93 (R-2859, review R-2889): the share of a cycle is given once, also when two people give it at the same moment.</summary>
    [Trait("Requirement", "FR-HRM-AST-04")]
    [Fact]
    public async Task S193_R_2859_FR_HRM_AST_04_of_two_people_who_give_the_same_consumable_at_once_one_does_and_the_other_reads_that_it_is_not_due()
    {
        var (org, hr, employment, _, type) = await RigAsync(kind: "consumable", ack: false);
        var employeeType = await _h.ScalarAsync<string>("select employee_type from hrm.employments where id = $1", Ct, employment);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(hr, $"{Base}/entitlements", new { companyId = org.Company, assetTypeId = type, employeeType, quantity = 2, cycleMonths = 12 }, Ct)).Status);
        var given = await AtOnceAsync("lock table hrm.consumable_issues in exclusive mode", () => _h.PostAsync(hr, $"{Base}/consumables/issue", new { employmentId = employment, assetTypeId = type }, Ct));
        Assert.Single(given, a => a.Status == HttpStatusCode.Created);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.asset.not_due"), RefusedOf(given));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.consumable_issues where employment_id = $1", employment));
    }

    private static (HttpStatusCode, string?) RefusedOf(Answer[] answers)
    {
        var refused = Assert.Single(answers, a => a.Status is not (HttpStatusCode.Created or HttpStatusCode.OK));
        return (refused.Status, refused.Json.GetProperty("title").GetString());
    }

    /// <summary>Sends the call twice while the test holds the row, so that both have read it before either writes.</summary>
    private Task<Answer[]> AtOnceAsync(string table, Guid row, Func<Task<Answer>> call) => AtOnceAsync($"select 1 from {table} where id = $1 for update", call, row);

    private async Task<Answer[]> AtOnceAsync(string holding, Func<Task<Answer>> call, params object[] values)
    {
        Task<Answer>[] both;
        await using (var gate = await _h.OwnerAsync(null, Ct))
        {
            await using var hold = await gate.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(gate, holding, Ct, values);
            both = [call(), call()];
            for (var i = 0; await CountAsync("select count(distinct pid) from pg_locks where not granted") < 2; i++)
            {
                Assert.True(i < 300, "the two calls did not both reach the row");
                await Task.Delay(50, Ct);
            }

            await hold.CommitAsync(Ct);
        }

        return await Task.WhenAll(both);
    }
}
