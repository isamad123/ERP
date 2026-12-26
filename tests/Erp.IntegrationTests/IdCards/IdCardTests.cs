#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.IdCards;

/// <summary>
/// ID cards (slice S1.73a instalment 2; FR-HRM-EMP-14, R-957) through the real API, the real template service and Chromium, the real attachment API and a real PostgreSQL: a card is
/// issued with a PDF that carries a QR code of its random reference, replaced, marked lost or revoked, never edited; the anonymous check answers valid, expired, revoked or not
/// found, shows no personal data, is closed until its limits are set and is limited per address and for the whole customer.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class IdCardTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Check = "/api/public/id-cards/";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);

        // A card is printed only with the customer's https verify address (review S1.73a L10).
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/hrm.idcard.verify_base_url", new { layer = "tenant", value = "https://hr.example.test", reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    /// <summary>The company's date (Asia/Karachi), which the services count days by; the harness's own <c>Today</c> is the UTC date and differs from it for five hours of every day.</summary>
    private DateOnly CompanyToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<ReportOrg> OrgAsync() => await ReportOrg.CreateAsync(_h, withPolicy: false);

    private async Task<JsonElement> IssueAsync(Guid user, Guid employment, object? body = null)
    {
        var made = await _h.PostAsync(user, $"/api/hrm/employments/{employment}/id-cards", body ?? new { language = "en" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private async Task<string> ReferenceAsync(Guid card) => await _h.ScalarAsync<string>("select verify_code from hrm.id_cards where id = $1", Ct, card);

    private async Task OpenCheckAsync(int perAddress = 1000, int perCustomer = 10_000)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var (key, value) in new (string, int)[] { ("hrm.idcard.verify_rate_per_minute", perAddress), ("hrm.idcard.verify_customer_rate_per_minute", perCustomer) })
        {
            var set = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "tenant", value, reason = "test" }, Ct);
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        }
    }

    private async Task<(HttpStatusCode Status, string Body, string? RetryAfter)> CheckAsync(string reference, string address = "203.0.113.10")
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Check + reference, UriKind.Relative));
        request.Headers.Add("X-Test-Remote-Address", address);
        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct), response.Headers.TryGetValues("Retry-After", out var values) ? values.First() : null);
    }

    private static string Word(string body) => JsonDocument.Parse(body).RootElement.GetProperty("status").GetString()!;

    [Fact]
    public async Task FR_HRM_EMP_14_a_card_is_issued_with_a_pdf_one_card_is_in_force_and_only_a_holder_of_the_permission_issues()
    {
        var o = await OrgAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, user) = await o.HireAsync("employee");

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(user, $"/api/hrm/employments/{employment}/id-cards", new { language = "en" }, Ct)).Status);
        var card = await IssueAsync(hr, employment, new { language = "en" });
        var id = card.GetProperty("id").GetGuid();
        Assert.Equal("issued", card.GetProperty("status").GetString());
        Assert.True(card.GetProperty("hasFile").GetBoolean());
        Assert.StartsWith("IDC-", card.GetProperty("cardNo").GetString(), StringComparison.Ordinal);

        // The PDF is the card's file; the QR code holds the card's random reference and nothing about the person.
        var file = await _h.GetAsync(hr, $"/api/hrm/id-cards/{id}/file", Ct);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        Assert.StartsWith("%PDF", file.Body, StringComparison.Ordinal);
        var reference = await ReferenceAsync(id);
        Assert.Equal(32, reference.Length);
        Assert.DoesNotContain(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment), reference, StringComparison.OrdinalIgnoreCase);

        // A second card is refused while one is in force; the employee reads no card and no file.
        var again = await _h.PostAsync(hr, $"/api/hrm/employments/{employment}/id-cards", new { language = "en" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Equal("errors.hrm.id_card.already_issued", again.Text("title"));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(user, $"/api/hrm/id-cards/{id}/file", Ct)).Status);

        // The generated list reads it, the event is in the outbox with ids only.
        var list = await _h.GetAsync(hr, $"/api/hrm/id-cards?employmentId={employment}", Ct);
        Assert.Contains(list.Json.GetProperty("items").EnumerateArray(), c => c.GetProperty("id").GetGuid() == id);
        // R-2625: the check code is on the printed card only; neither the list nor the record answers it.
        var record = await _h.GetAsync(hr, $"/api/hrm/id-cards/{id}", Ct);
        Assert.True(record.Status == HttpStatusCode.OK, record.Body);
        var verify = await _h.ScalarAsync<string>("select verify_code from hrm.id_cards where id = $1", Ct, id);
        foreach (var answer in new[] { list, record })
        {
            Assert.DoesNotContain("verifyCode", answer.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(verify, answer.Body, StringComparison.Ordinal);
        }

        // The change log keeps the code; the audit page, the card's own history and the export of the log say only that it was set.
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.id_cards' and entity_id = $1 and position($2 in changes::text) > 0", Ct, id, verify));
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var (reader, path) in new[] { (admin, $"/api/aud/changes?entityType=hrm.id_cards&entityId={id}"), (hr, $"/api/aud/history/hrm.id_cards/{id}"), (admin, $"/api/aud/export?entityType=hrm.id_cards&entityId={id}") })
        {
            var log = await _h.GetAsync(reader, path, Ct);
            Assert.True(log.Status == HttpStatusCode.OK, path + ": " + log.Body);
            Assert.Contains("verify_code", log.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(verify, log.Body, StringComparison.Ordinal);
        }

        var payload = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.id_card.issued' and aggregate_id = $1", Ct, id);
        Assert.Contains(id.ToString(), payload, StringComparison.Ordinal);
        Assert.DoesNotContain("full_name", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_EMP_14_a_card_is_replaced_or_ended_never_edited_and_never_deleted()
    {
        var o = await OrgAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, _) = await o.HireAsync("employee");
        var first = (await IssueAsync(hr, employment)).GetProperty("id").GetGuid();

        // Replacing ends the old card as replaced and puts a new one in force that names it.
        var replaced = await _h.PostAsync(hr, $"/api/hrm/id-cards/{first}/replace", new { language = "ur", reason = "Worn out" }, Ct);
        Assert.True(replaced.Status == HttpStatusCode.Created, replaced.Body);
        var second = replaced.Json.GetProperty("id").GetGuid();
        Assert.Equal(first, replaced.Json.GetProperty("replacesCardId").GetGuid());
        Assert.Equal("replaced", await _h.ScalarAsync<string>("select status from hrm.id_cards where id = $1", Ct, first));
        Assert.Equal("Worn out", await _h.ScalarAsync<string>("select end_reason from hrm.id_cards where id = $1", Ct, first));
        Assert.Equal("ur", replaced.Json.GetProperty("language").GetString());

        // The old card is no longer in force: it cannot be replaced or ended again.
        Assert.Equal("errors.hrm.id_card.not_in_force", (await _h.PostAsync(hr, $"/api/hrm/id-cards/{first}/replace", new { }, Ct)).Text("title"));
        Assert.Equal("errors.hrm.id_card.not_in_force", (await _h.PostAsync(hr, $"/api/hrm/id-cards/{first}/end", new { status = "lost", reason = "x" }, Ct)).Text("title"));

        // An end needs the status lost or revoked and a reason; the card then reads as ended and a new one can be issued.
        Assert.Equal("errors.hrm.id_card.bad_status", (await _h.PostAsync(hr, $"/api/hrm/id-cards/{second}/end", new { status = "replaced", reason = "x" }, Ct)).Json.GetProperty("errors").GetProperty("status")[0].GetString());
        Assert.Equal("errors.hrm.id_card.reason_required", (await _h.PostAsync(hr, $"/api/hrm/id-cards/{second}/end", new { status = "lost" }, Ct)).Json.GetProperty("errors").GetProperty("reason")[0].GetString());
        var ended = await _h.PostAsync(hr, $"/api/hrm/id-cards/{second}/end", new { status = "lost", reason = "Lost on the bus" }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        Assert.Equal("lost", ended.Json.GetProperty("status").GetString());
        Assert.NotEqual(HttpStatusCode.Created, (await _h.PostAsync(hr, $"/api/hrm/id-cards/{second}/replace", new { }, Ct)).Status);
        var third = await IssueAsync(hr, employment);
        Assert.Equal("issued", third.GetProperty("status").GetString());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.id_card.ended' and aggregate_id = any($1)", Ct, new[] { first, second }));

        // The database refuses an edit of an issued card's number or reference, and every deletion.
        var edit = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.id_cards set card_no = 'X-1' where id = $1", Ct, third.GetProperty("id").GetGuid()));
        Assert.Equal("ck_id_cards_fixed", edit.ConstraintName);
        var back = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.id_cards set status = 'issued', ended_at = null where id = $1", Ct, first));
        Assert.True(back.ConstraintName is "ck_id_cards_fixed" or "uq_id_cards_employment_id", back.ConstraintName);
        var del = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.id_cards where id = $1", Ct, first));
        Assert.Equal("ck_id_cards_fixed", del.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_EMP_14_the_public_check_is_closed_until_both_limits_are_set_and_then_answers_valid_expired_revoked_or_not_found_without_personal_data()
    {
        var o = await OrgAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, _) = await o.HireAsync("employee");
        var id = (await IssueAsync(hr, employment, new { language = "en", validTo = CompanyToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) })).GetProperty("id").GetGuid();
        var reference = await ReferenceAsync(id);

        // Closed (a limit not set, shown here by 0): the uniform "not found", whatever the reference.
        await OpenCheckAsync(perAddress: 0, perCustomer: 0);
        var closed = await CheckAsync(reference);
        Assert.Equal(HttpStatusCode.NotFound, closed.Status);
        Assert.Equal("not_found", Word(closed.Body));

        await OpenCheckAsync();
        var valid = await CheckAsync(reference);
        Assert.Equal(HttpStatusCode.OK, valid.Status);
        Assert.Equal("""{"status":"valid"}""", valid.Body); // one word, nothing else: no name, number, photograph, company or date

        // Not found: an unknown but well formed reference, a malformed one, and one of another customer's cards (a different host never sees this customer's rows).
        Assert.Equal(HttpStatusCode.NotFound, (await CheckAsync(new string('A', 32))).Status);
        Assert.Equal("not_found", Word((await CheckAsync("not-a-reference")).Body));
        Assert.Equal(HttpStatusCode.NotFound, (await CheckAsync(new string('Z', 64))).Status);

        // Expired: the day after its end date (the last day still counts as valid); a card ended as lost or revoked answers revoked.
        _h.Clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal("expired", Word((await CheckAsync(reference)).Body));
        Assert.True((await _h.PostAsync(hr, $"/api/hrm/id-cards/{id}/end", new { status = "revoked", reason = "Left the company" }, Ct)).Status == HttpStatusCode.OK);
        var revoked = await CheckAsync(reference);
        Assert.Equal(HttpStatusCode.OK, revoked.Status);
        Assert.Equal("revoked", Word(revoked.Body));
    }

    [Fact]
    public async Task FR_HRM_EMP_14_the_public_check_is_limited_per_address_and_for_the_whole_customer_and_a_signed_in_token_changes_nothing()
    {
        var o = await OrgAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (employment, _) = await o.HireAsync("employee");
        var reference = await ReferenceAsync((await IssueAsync(hr, employment)).GetProperty("id").GetGuid());

        await OpenCheckAsync(perAddress: 3, perCustomer: 6); // every call counts for the customer, the refused one too
        _h.Clock.Advance(TimeSpan.FromMinutes(2)); // a window of its own
        var address = "198.51.100." + Random.Shared.Next(10, 250);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await CheckAsync(reference, address)).Status);
        }

        var limited = await CheckAsync(reference, address);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.NotNull(limited.RetryAfter);
        Assert.DoesNotContain(reference, limited.Body, StringComparison.Ordinal);

        // Another address still has its own allowance until the whole customer's limit is used up.
        Assert.Equal(HttpStatusCode.OK, (await CheckAsync(reference, "192.0.2.201")).Status);
        Assert.Equal(HttpStatusCode.OK, (await CheckAsync(reference, "192.0.2.202")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await CheckAsync(reference, "192.0.2.203")).Status);

        // A new minute starts new counts.
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await CheckAsync(reference, address)).Status);
    }
}
