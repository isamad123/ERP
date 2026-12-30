#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Payslips;

/// <summary>
/// The phone's own pay (slice S1.68d, CR-162, R-1210 to R-1215; FR-HRM-MOB-80 to -82, PAY-40, MSEC-09, GHR-06) through the real API, the real phone session gate (S1.61a), the real payslip
/// engine and worker of S1.40b and a real PostgreSQL: the pay summary of one's own employment behind a fresh step-up, another person's payslip "not found", the salary class honoured, the
/// access log written, the phone's pay settings served, and the payslip notice pushed with a title key and a link only.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MyPayTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Summary = "/api/hrm/me/pay/summary";
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mpy");
        _h.Clock.Reset();
        await Licensed.WaitAsync(Ct);
        try
        {
            if (LicensedCodes.Add(_h.Code))
            {
                await LocationRig.LicenseAsync(fx, _h.Code); // the add-on mobile.apps: phones may sign in
            }
        }
        finally
        {
            Licensed.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Phone(Guid Device, Guid Session, string Token);

    /// <summary>A registered, trusted phone and a device-bound session of a user (S1.61a), as the app signs in; no step-up yet.</summary>
    private async Task<Phone> PhoneAsync(Guid user)
    {
        var device = Guid.CreateVersion7();
        var session = Guid.CreateVersion7();
        var now = _h.Clock.UtcNow;
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Test phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, Ct, device, user, "h-" + Guid.NewGuid().ToString("N"), now);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, Ct, session, user, now, now.AddDays(30), "r-" + Guid.NewGuid().ToString("N"), device);
        return new Phone(device, session, _h.Fixture.SessionToken(_h.Code, user, session, device));
    }

    /// <summary>
    /// Review S1.76b M4: every other door to the same pay, with a real locked run and the shipped employee role. A phone waiting for approval, and a trusted one without a fresh proof, get
    /// nothing from any of them; the same person in a browser reads them as before, and so does the phone after the proof.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    public async Task FR_HRM_MSEC_09_MOB_81_S176b_M4_no_address_gives_a_phone_its_owners_pay_before_it_is_trusted_and_the_password_proven_and_a_browser_reads_as_before()
    {
        var r = await SlipsAsync();
        var phone = await PhoneAsync(r.UserA);
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, r.Run, r.A);
        var line = await _h.ScalarAsync<Guid>("select id from hrm.pay_result_lines where result_id = $1 limit 1", Ct, result);
        var year = await _h.ScalarAsync<int>("select tax_year from hrm.pay_results where id = $1", Ct, result);
        string[] pay =
        [
            "/api/hrm/pay-results", $"/api/hrm/pay-results/{result}", "/api/hrm/pay-result-lines", $"/api/hrm/pay-result-lines/{line}", $"/api/hrm/rewards/{r.A}/{year}",
            $"/api/aud/history/hrm.pay_results/{result}",
        ];
        async Task RefusedAsync(string title)
        {
            foreach (var path in pay.Append($"/api/hrm/employments/{r.A}/payslips")) // the last one is HR's, with the same amounts
            {
                var got = await GetAsync(phone.Token, path);
                Assert.True(got.Status == HttpStatusCode.Forbidden && Title(got.Body) == title, $"{path}: {(int)got.Status} {got.Body}");
            }
        }

        await _h.ExecAsync("update iam.devices set trust_state = 'pending' where id = $1", Ct, phone.Device);
        await RefusedAsync("errors.iam.device.not_trusted");
        // Somebody without the permission gets the ordinary refusal from the generated addresses and the history, whatever the state of the phone.
        var stranger = await PhoneAsync(await _h.UserAsync(Ct));
        await _h.ExecAsync("update iam.devices set trust_state = 'pending' where id = $1", Ct, stranger.Device);
        foreach (var path in new[] { "/api/hrm/pay-results", $"/api/hrm/pay-results/{result}", "/api/hrm/pay-result-lines", $"/api/aud/history/hrm.pay_results/{result}" })
        {
            var got = await GetAsync(stranger.Token, path);
            Assert.True(got.Status == HttpStatusCode.Forbidden && Title(got.Body) == "errors.access.forbidden", $"{path}: {(int)got.Status} {got.Body}");
        }

        // What is not pay stays open to that phone, the history of such a record too.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(phone.Token, $"/api/aud/history/hrm.employments/{r.A}")).Status);
        await _h.ExecAsync("update iam.devices set trust_state = 'trusted' where id = $1", Ct, phone.Device);
        await RefusedAsync("errors.iam.step_up.required");

        await StepUpAsync(phone);
        foreach (var path in pay)
        {
            var byPhone = await GetAsync(phone.Token, path);
            var byBrowser = await GetAsync(_h.Token(r.UserA), path);
            Assert.True(byBrowser.Status == HttpStatusCode.OK, $"{path}: {(int)byBrowser.Status} {byBrowser.Body}");
            Assert.True(byPhone.Status == HttpStatusCode.OK, $"{path}: {(int)byPhone.Status} {byPhone.Body}");
        }
    }

    private Task StepUpAsync(Phone phone, TimeSpan ago = default) =>
        _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, _h.Clock.UtcNow - ago);

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string token, string path)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), token);
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement.Clone();

    private static string Title(string body) => body.Length > 0 && body[0] == '{' && Json(body).TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;

    private async Task<PayslipRig> SlipsAsync()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        return r;
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-80")]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    [Trait("Requirement", "FR-HRM-PAY-40")]
    public async Task S168d_FR_HRM_MOB_80_PAY_40_the_pay_summary_is_the_callers_own_behind_a_fresh_step_up_with_the_payslip_breakdown_year_to_date_and_the_phone_settings()
    {
        var r = await SlipsAsync();
        var slipA = await r.SlipAsync(r.A);
        var slipB = await r.SlipAsync(r.B);
        var phone = await PhoneAsync(r.UserA);

        // MOB-81: a phone opens pay only after a fresh proof (S1.61a step-up), as the payslip routes do.
        var first = await GetAsync(phone.Token, Summary);
        Assert.Equal(HttpStatusCode.Forbidden, first.Status);
        Assert.Equal("errors.iam.step_up.required", Title(first.Body));
        await StepUpAsync(phone);
        var got = await GetAsync(phone.Token, Summary);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        var body = Json(got.Body);
        Assert.Equal(r.A, body.GetProperty("employmentId").GetGuid());
        Assert.False(body.GetProperty("amountsHidden").GetBoolean());
        var slips = body.GetProperty("payslips");
        Assert.Equal(1, slips.GetArrayLength());
        Assert.Equal(slipA, slips[0].GetProperty("id").GetGuid());
        var net = await r.Pay.NetAsync(r.Run, r.A);
        Assert.Equal(net, slips[0].GetProperty("net").GetDecimal());
        var breakdown = body.GetProperty("breakdown");
        Assert.Equal(slipA, breakdown.GetProperty("payslipId").GetGuid());
        Assert.Equal(net, breakdown.GetProperty("net").GetDecimal());
        Assert.True(breakdown.GetProperty("earnings").GetArrayLength() > 0);
        Assert.Equal(breakdown.GetProperty("gross").GetDecimal(), breakdown.GetProperty("earnings").EnumerateArray().Sum(l => l.GetProperty("amount").GetDecimal()));
        Assert.Equal(net, breakdown.GetProperty("yearToDate").GetProperty("net").GetDecimal()); // the only locked result of the tax year
        Assert.Equal(1, breakdown.GetProperty("yearToDate").GetProperty("periods").GetInt32());
        Assert.Equal(0, breakdown.GetProperty("employer").GetArrayLength()); // the company does not print the employer's side (hrm.pay.slip_show_employer_cost off)

        // R-3265 (gap B33, FR-HRM-MOB-80): the shipped employee role reads the history of their own salary, up to today.
        var history = body.GetProperty("salaryHistory").EnumerateArray().ToList();
        Assert.Equal(await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1", Ct, r.A), history.Count);
        Assert.Equal(await _h.ScalarAsync<decimal>("select gross_amount from hrm.compensation_assignments where employment_id = $1 order by valid_from desc limit 1", Ct, r.A), history[0].GetProperty("grossAmount").GetDecimal());
        Assert.True(history[0].GetProperty("current").GetBoolean());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.compensation_assignments' and 'gross_amount' = any(fields)", Ct, r.UserA) >= 1);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("loans").ValueKind);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("claims").ValueKind);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("certificates").GetProperty("items").ValueKind);
        // MD-27 and R-1213: the shipped values: nothing kept on the phone, no idle masking, no PDF handed on.
        var mobile = body.GetProperty("mobile");
        Assert.Equal(0, mobile.GetProperty("cachePayrollMinutes").GetInt32());
        Assert.Equal(0, mobile.GetProperty("idleMaskSeconds").GetInt32());
        Assert.False(mobile.GetProperty("downloadAllowed").GetBoolean());

        // Access-logged as the web's payslip file is (one row naming the salary fields it showed).
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_results' and 'net' = any(fields) and action = 'view'", Ct, r.UserA) >= 1);

        // Another person's employment or payslip is "not found", never "forbidden".
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(phone.Token, $"{Summary}?employmentId={r.B}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(phone.Token, $"{Summary}?payslipId={slipB}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(phone.Token, $"/api/hrm/payslips/{slipB}")).Status);
        var chosen = await GetAsync(phone.Token, $"{Summary}?payslipId={slipA}");
        Assert.Equal(HttpStatusCode.OK, chosen.Status);

        // The step-up lasts iam.step_up.minutes (5 by default): an older proof asks again, for the summary and the file alike.
        await StepUpAsync(phone, TimeSpan.FromMinutes(6));
        Assert.Equal("errors.iam.step_up.required", Title((await GetAsync(phone.Token, Summary)).Body));
        Assert.Equal("errors.iam.step_up.required", Title((await GetAsync(phone.Token, $"/api/hrm/payslips/{slipA}/file")).Body));

        // A browser session is not a phone: the gate lets it through to the same permission and scope.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(_h.Token(r.UserA), Summary)).Status);

        // MSEC-09: a revoked phone fetches nothing, not even with a fresh proof.
        await StepUpAsync(phone);
        await _h.ExecAsync("update iam.devices set trust_state = 'revoked', wipe_requested_at = $2 where id = $1", Ct, phone.Device, _h.Clock.UtcNow);
        var revoked = await GetAsync(phone.Token, $"/api/hrm/payslips/{slipA}/file");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.Status);
        Assert.DoesNotContain("%PDF", revoked.Body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-80")]
    public async Task R3265_FR_HRM_MOB_80_the_employee_sees_no_raise_that_has_not_begun_nothing_of_the_arrangement_and_no_amount_a_field_rule_hides()
    {
        var r = await SlipsAsync();
        var before = Json((await GetAsync(_h.Token(r.UserA), Summary)).Body).GetProperty("salaryHistory").GetArrayLength();
        var today = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime);

        // The last arrangement ends in ten days and a raise follows: the person hears of it from the company, not from this list.
        await _h.ExecAsync("update hrm.compensation_assignments set valid_to = $2 where employment_id = $1 and valid_to is null", Ct, r.A, today.AddDays(10));
        await _h.RowAsync("hrm.compensation_assignments", r.Pay.Rig.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = r.A, ["valid_from"] = today.AddDays(10), ["valid_to"] = null, ["gross_amount"] = 987654m, ["currency_code"] = "PKR",
            ["structure_id"] = await _h.ScalarAsync<Guid>("select structure_id from hrm.compensation_assignments where employment_id = $1 limit 1", Ct, r.A),
            ["event_id"] = await _h.ScalarAsync<Guid>("select event_id from hrm.compensation_assignments where employment_id = $1 limit 1", Ct, r.A),
        }, Ct);
        var answer = await GetAsync(_h.Token(r.UserA), Summary);
        var shown = Json(answer.Body).GetProperty("salaryHistory").EnumerateArray().ToList();
        Assert.Equal(before, shown.Count);
        Assert.DoesNotContain("987654", Erp.IntegrationTests.Web.Answers.WithoutIds(answer.Body), StringComparison.Ordinal);
        // Neither the last day of today's salary, which would say when the next one starts (R-3610), nor the reason of a change (R-3616).
        Assert.True(shown[0].GetProperty("current").GetBoolean());
        Assert.Equal(JsonValueKind.Null, shown[0].GetProperty("validTo").ValueKind);
        Assert.DoesNotContain(PayRuns.PayRunRig.Iso(today.AddDays(10)), Json(answer.Body).GetProperty("salaryHistory").ToString(), StringComparison.Ordinal);
        Assert.All(shown, h => Assert.Equal(JsonValueKind.Null, h.GetProperty("reasonCode").ValueKind));

        // Whoever may read the whole arrangement sees both.
        var reader = await _h.RoleAsync(Ct, ["hrm.pay.compensation.read"], [("*", "own")], [("*", "class:salary", "read_only")]);
        await _h.AssignAsync(r.UserA, reader, null, today.AddDays(-1), null, Ct);
        var full = Json((await GetAsync(_h.Token(r.UserA), Summary)).Body).GetProperty("salaryHistory").EnumerateArray().ToList();
        Assert.Equal(before + 1, full.Count);
        Assert.Equal(PayRuns.PayRunRig.Iso(today.AddDays(10)), full[1].GetProperty("validTo").GetString());
        Assert.Equal(JsonValueKind.String, full[1].GetProperty("reasonCode").ValueKind);
        await _h.ExecAsync("delete from iam.user_roles where user_id = $1 and role_id = $2", Ct, r.UserA, reader);

        // The arrangement, its components and a waiting change stay with hrm.pay.compensation.read, also for one's own.
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(_h.Token(r.UserA), $"/api/hrm/employments/{r.A}/compensation")).Status);

        // A role with the right whose field rules hide pay shows the dates and no amount.
        await _h.ExecAsync("delete from iam.user_roles where user_id = $1", Ct, r.UserA);
        await _h.AssignAsync(r.UserA, await _h.RoleAsync(Ct, ["hrm.pay_results.read", "hrm.pay.salary_history.read_own", "hrm.employments.read"], [("*", "own")], [("hrm.pay.salary_history", "gross_amount", "hidden")]), null, today.AddDays(-1), null, Ct);
        var hidden = Json((await GetAsync(_h.Token(r.UserA), Summary)).Body).GetProperty("salaryHistory");
        Assert.Equal(before, hidden.GetArrayLength());
        Assert.All(hidden.EnumerateArray(), h => Assert.False(h.TryGetProperty("grossAmount", out _)));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-80")]
    [Trait("Requirement", "FR-HRM-PAY-40")]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    public async Task S168d_review_M1_M3_L3_a_rehired_person_sees_every_own_employments_payslips_other_own_pay_reads_ask_the_gate_and_each_table_shown_is_logged()
    {
        var r = await SlipsAsync();
        var slipA = await r.SlipAsync(r.A);
        var slipB = await r.SlipAsync(r.B);
        // B's employment becomes an earlier employment of A's user (a rehire: the earlier one separated, its payslips stay the person's, as on the web).
        await _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, r.B);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, r.UserA, r.B);
        var web = await GetAsync(_h.Token(r.UserA), "/api/hrm/my/payslips");
        Assert.Equal(2, Json(web.Body).GetProperty("items").GetArrayLength());

        var phone = await PhoneAsync(r.UserA);
        await StepUpAsync(phone);
        var got = await GetAsync(phone.Token, Summary);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        var body = Json(got.Body);
        Assert.Equal(r.A, body.GetProperty("employmentId").GetGuid()); // the current employment's loans, claims and settings
        Assert.Equal(new[] { slipA, slipB }.Order().ToArray(), body.GetProperty("payslips").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).Order().ToArray());
        Assert.Equal(2, body.GetProperty("employments").GetArrayLength());
        Assert.Contains(body.GetProperty("payslips").EnumerateArray(), p => p.GetProperty("employmentId").GetGuid() == r.B);

        // The push link of the earlier employment's payslip opens it.
        var earlier = await GetAsync(phone.Token, $"{Summary}?payslipId={slipB}");
        Assert.True(earlier.Status == HttpStatusCode.OK, earlier.Body);
        Assert.Equal(slipB, Json(earlier.Body).GetProperty("breakdown").GetProperty("payslipId").GetGuid());
        Assert.Equal(r.B, Json(earlier.Body).GetProperty("employmentId").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(phone.Token, $"{Summary}?payslipId={slipB}&employmentId={r.A}")).Status);
        // Somebody else (the payroll officer, who may read every payslip on the web) has no own payslip here: "not found".
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_h.Token(r.Officer), $"{Summary}?payslipId={slipA}")).Status);

        // L3: each table whose amounts were shown has its own access-log row.
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_result_lines' and 'amount' = any(fields)", Ct, r.UserA) >= 1);

        // M3: the other own-pay reads ask the same fresh proof on a phone (a browser is not affected).
        await StepUpAsync(phone, TimeSpan.FromMinutes(6));
        foreach (var path in new[] { "/api/hrm/my/rewards", "/api/hrm/my/provident-fund", "/api/hrm/my/benefits", "/api/hrm/me/settlement", "/api/hrm/me/tax-declarations" })
        {
            Assert.Equal("errors.iam.step_up.required", Title((await GetAsync(phone.Token, path)).Body));
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    [Trait("Requirement", "GHR-06")]
    public async Task S168d_FR_HRM_MOB_81_GHR_06_a_role_without_the_salary_class_gets_the_list_without_any_amount_and_nothing_is_logged_as_shown()
    {
        var r = await SlipsAsync();
        var user = await _h.UserAsync(Ct);
        var role = await _h.RoleAsync(Ct, ["hrm.pay_results.read", "hrm.pay_result_lines.read", "hrm.loans.read", "hrm.loan_transactions.read", "hrm.expense_claims.read"], [("*", "own")], [("*", "class:salary", "hidden")]);
        await _h.AssignAsync(user, role, null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, r.B);

        var got = await GetAsync(_h.Token(user), Summary);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        var body = Json(got.Body);
        Assert.True(body.GetProperty("amountsHidden").GetBoolean());
        var slip = body.GetProperty("payslips")[0];
        Assert.False(slip.TryGetProperty("net", out _));
        var breakdown = body.GetProperty("breakdown");
        Assert.False(breakdown.TryGetProperty("net", out _));
        Assert.False(breakdown.TryGetProperty("gross", out _));
        Assert.False(breakdown.TryGetProperty("yearToDate", out _));
        Assert.All(breakdown.GetProperty("earnings").EnumerateArray(), l => Assert.False(l.TryGetProperty("amount", out _)));
        var net = await r.Pay.NetAsync(r.Run, r.B);
        Assert.DoesNotContain(net.ToString("0.0000", CultureInfo.InvariantCulture), got.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_results'", Ct, user));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-82")]
    [Trait("Requirement", "FR-HRM-NTF-06")]
    public async Task S168d_FR_HRM_MOB_82_the_payslip_notice_is_pushed_with_a_title_key_and_a_link_only_and_no_amount_reaches_the_push()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        var phone = await PhoneAsync(r.UserA);
        var token = Guid.CreateVersion7();
        var now = _h.Clock.UtcNow;
        await _h.ExecAsync("""
            insert into ntf.push_tokens (id, device_id, user_id, provider, token, token_hash, registered_at, failure_count, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 'test', $4, $5, $6, 0, 'active', $6, $3, $6, $3, 1)
            """, Ct, token, phone.Device, r.UserA, new byte[] { 1, 2, 3 }, Guid.NewGuid().ToString("N"), now);
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        var slip = await r.SlipAsync(r.A);

        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            var provider = rig.Provider();
            for (var i = 0; i < 5 && (await provider.GetRequiredService<EventDispatcher>().DispatchOnceAsync(_h.Code, Ct)).Count > 0; i++)
            {
            }
        }

        var payloads = new List<string>();
        await using (var c = await _h.OwnerAsync(null, Ct))
        await using (var cmd = new Npgsql.NpgsqlCommand("select payload::text from ntf.outbound_messages where channel = 'push' and recipient = $1 and event_code = 'hrm.payslip.available'", c))
        {
            cmd.Parameters.AddWithValue(token.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                payloads.Add(reader.GetString(0));
            }
        }

        var push = Assert.Single(payloads);
        var json = Json(push);
        Assert.Equal(["language", "link", "titleKey"], json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("notifications.push.hrm.payslip.available", json.GetProperty("titleKey").GetString());
        Assert.Equal($"/me/payslips?slip={slip}", json.GetProperty("link").GetString());
        // No salary figure in any form: not the net, gross or deductions with or without places or grouping.
        var result = await _h.ScalarAsync<string>("select concat_ws('|', gross::text, deductions::text, net::text) from hrm.pay_results where id = (select result_id from hrm.payslips where id = $1)", Ct, slip);
        foreach (var amount in result.Split('|').Select(decimal.Parse))
        {
            foreach (var form in new[] { "0.0000", "0.##", "#,##0", "0" })
            {
                Assert.DoesNotContain(amount.ToString(form, CultureInfo.InvariantCulture), push.Replace(slip.ToString(), string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
            }
        }

        Assert.Equal(BaselineSeed.SystemUserId, await _h.ScalarAsync<Guid>("select created_by from ntf.outbound_messages where channel = 'push' and recipient = $1", Ct, token.ToString("D")));
    }
}
