#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Payslips;

/// <summary>
/// Payslips of slice S1.40b through the real API, the real template and PDF engine, a real worker and a real PostgreSQL: FR-HRM-PAY-28 (a payslip is made only for a locked run, one PDF per employee, English and
/// Urdu; the protected copy opens only with the password of the company's rule in a PDF reader and its password is never stored in clear, logged or returned; year-to-date comes from the locked results; a
/// regeneration is a new version and the old one stays), FR-HRM-DOC-08 and GHR-06 (an employee reads only their own, other roles need the right and the data scope, no amount is in the notice), FR-HRM-SSP-01
/// (the employee's own list and download), FR-XM-05 (a payslip is never changed or deleted by anybody, the database refuses it).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayslipTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Slip = "/api/hrm/payslips";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S140b_FR_HRM_PAY_28_a_payslip_is_made_only_for_a_locked_run_one_pdf_per_employee_with_year_to_date_and_both_languages()
    {
        var r = await PayslipRig.CreateAsync(_h, fx, lockRun: false);
        var calculated = await r.CalculatedRunAsync();

        // Not locked yet: refused, nothing queued (the database refuses it as well).
        var early = await r.GenerateAsync(calculated);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("errors.hrm.payslip.run_not_final", early.Json.GetProperty("title").GetString());

        await r.LockAsync(calculated);
        var queued = await r.GenerateAsync();
        Assert.Equal(HttpStatusCode.Accepted, queued.Status);
        await r.JobsAsync();

        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where pay_run_id = $1 and status = 'generated' and version = 1", Ct, r.Run));
        var status = await _h.GetAsync(r.Officer, $"{PayslipRig.Runs}/{r.Run}/payslips", Ct);
        Assert.Equal(HttpStatusCode.OK, status.Status);
        Assert.Equal(2, status.Json.GetProperty("summary").GetProperty("generated").GetInt32());
        Assert.Equal(0, status.Json.GetProperty("summary").GetProperty("missing").GetInt32());
        Assert.Equal(2, status.Json.GetProperty("summary").GetProperty("noticesQueued").GetInt32());

        // The employee's own payslip: the PDF opens without a password after sign-in, shows the English and the Urdu labels, the amounts and the year to date.
        var slipA = await r.SlipAsync(r.A);
        var bytes = await r.BytesAsync(r.UserA, slipA);
        var (exit, text) = await PayslipRig.ReadAsync(bytes, null);
        Assert.Equal(0, exit);
        Assert.Contains("Payslip", text, StringComparison.Ordinal);
        var netA = await r.Pay.NetAsync(r.Run, r.A);
        Assert.Contains(netA.ToString("N2", System.Globalization.CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
        Assert.Contains("Year to date", text, StringComparison.Ordinal);
        Assert.Contains(text, c => c is (>= '\u0600' and <= '\u06FF') or (>= '\uFB50' and <= '\uFEFF')); // the Urdu labels are in the document
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where id = $1 and file_checksum <> ''", Ct, slipA));

        // The year to date is the sum of the employee's locked results of the tax year (one period here).
        var detail = await _h.GetAsync(r.UserA, $"{Slip}/{slipA}", Ct);
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.Equal(netA, detail.Json.GetProperty("yearToDate").GetProperty("net").GetDecimal());
        Assert.Equal(1, detail.Json.GetProperty("yearToDate").GetProperty("periods").GetInt32());

        // The employee's list holds only their own; the opening was recorded once.
        var mine = await _h.GetAsync(r.UserA, "/api/hrm/my/payslips", Ct);
        Assert.Equal(1, PayslipRig.Items(mine).GetArrayLength());
        Assert.Equal(slipA, PayslipRig.Items(mine)[0].GetProperty("id").GetGuid());
        Assert.Equal(netA, PayslipRig.Items(mine)[0].GetProperty("net").GetDecimal());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where id = $1 and read_at is not null", Ct, slipA));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where id = $1 and read_at is not null", Ct, await r.SlipAsync(r.B)));
    }

    [Fact]
    public async Task S140b_FR_HRM_DOC_08_GHR_06_an_employee_reads_only_their_own_payslip_and_others_need_the_right_and_the_scope()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        var slipA = await r.SlipAsync(r.A);
        var slipB = await r.SlipAsync(r.B);

        // Another employee's payslip is not found (never "forbidden"), in the detail, the file and the lists.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.UserA, $"{Slip}/{slipB}", Ct)).Status);
        using (var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.UserA)))
        {
            using var other = await client.GetAsync(new Uri($"{Slip}/{slipB}/file", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        }

        Assert.Equal(1, PayslipRig.Items(await _h.GetAsync(r.UserB, "/api/hrm/my/payslips", Ct)).GetArrayLength());

        // An employee cannot make, list a run's payslips, list another person's, resend or open the reports.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.UserA, $"{PayslipRig.Runs}/{r.Run}/payslips", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, $"{PayslipRig.Runs}/{r.Run}/payslips", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, $"/api/hrm/employments/{r.B}/payslips", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.UserA, $"{Slip}/{slipA}/resend", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, "/api/hrm/payroll-reports", Ct)).Status);

        // The officer with the right reads both; an officer without the salary class does not see the payslips of others.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Officer, $"{Slip}/{slipB}", Ct)).Status);
        var noSalary = await _h.UserAsync(Ct);
        await _h.AssignAsync(noSalary, await _h.RoleAsync(Ct, ["hrm.pay.payslip.read_all", "hrm.pay_results.read", "hrm.employments.read"], [("*", "all")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(noSalary, $"{Slip}/{slipB}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(noSalary, "/api/hrm/my/payslips", Ct)).Status);

        // Every payslip file is sensitive: the downloads are in the access log.
        _ = await r.BytesAsync(r.Officer, slipB);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.payslips' and entity_id = $1", Ct, slipB) >= 1);
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_28_the_protected_copy_opens_only_with_the_password_and_the_password_is_never_stored_in_clear_logged_or_returned()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        var slip = await r.SlipAsync(r.A);

        // The default rule is the employee's own slip password: none chosen yet, no protected copy; a short or blank-padded one is refused.
        var status = await _h.GetAsync(r.UserA, "/api/hrm/my/payslip-password", Ct);
        Assert.Equal("user_set", status.Json.GetProperty("rule").GetString());
        Assert.False(status.Json.GetProperty("isSet").GetBoolean());
        using (var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.UserA)))
        {
            using var early = await client.GetAsync(new Uri($"{Slip}/{slip}/file?protected=true", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(r.UserA, "/api/hrm/my/payslip-password", new { password = "short" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(r.UserA, "/api/hrm/my/payslip-password", new { password = " padded-secret " }, Ct)).Status);
        const string secret = "alpha-alpha-alpha-1";
        var set = await _h.PutAsync(r.UserA, "/api/hrm/my/payslip-password", new { password = secret }, Ct);
        Assert.Equal(HttpStatusCode.OK, set.Status);
        Assert.DoesNotContain(secret, set.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, (await _h.GetAsync(r.UserA, "/api/hrm/my/payslip-password", Ct)).Body, StringComparison.Ordinal);

        var protectedBytes = await r.BytesAsync(r.UserA, slip, protectedCopy: true);
        Assert.NotEqual(0, (await PayslipRig.ReadAsync(protectedBytes, null)).Exit);
        Assert.NotEqual(0, (await PayslipRig.ReadAsync(protectedBytes, "not-the-password")).Exit);
        var (exit, text) = await PayslipRig.ReadAsync(protectedBytes, secret);
        Assert.Equal(0, exit);
        Assert.Contains("Payslip", text, StringComparison.Ordinal);

        // Never in clear: not in the table, not in the change log, not in the access log, not in any outbox event.
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payslip_passwords where position(convert_to($1, 'UTF8') in secret) > 0", Ct, secret));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where changes::text like '%' || $1 || '%'", Ct, secret));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.payslips' and fields::text like '%' || $1 || '%'", Ct, secret));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where payload::text like '%' || $1 || '%'", Ct, secret));

        // The other rule: the last digits of the national ID and the year of birth, worked out when the copy is made and never kept.
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.B);
        var identifier = await _h.PostAsync(r.Pay.Rig.Hr, $"/api/hrm/persons/{person}/identifiers", new { kind = "cnic", countryCode = "PK", value = "35202-1234567-9" }, Ct);
        Assert.True(identifier.Status is HttpStatusCode.OK or HttpStatusCode.Created, identifier.Body);
        await _h.ExecAsync("update hrm.persons set date_of_birth = '1990-06-15' where id = $1", Ct, person);
        await r.Pay.Rig.SettingAsync("hrm.pay.slip_password_rule", "id_digits_birth_year");
        var slipB = await r.SlipAsync(r.B);
        using (var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.UserB)))
        {
            using var noKinds = await client.GetAsync(new Uri($"{Slip}/{slipB}/file?protected=true", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.Conflict, noKinds.StatusCode); // the product names no identifier kind: the company must say which one the rule uses
        }

        await r.Pay.Rig.SettingAsync("hrm.pay.slip_password_id_kinds", new[] { "cnic" });
        var byRule = await r.BytesAsync(r.UserB, slipB, protectedCopy: true);
        Assert.Equal(0, (await PayslipRig.ReadAsync(byRule, "56791990")).Exit);
        Assert.NotEqual(0, (await PayslipRig.ReadAsync(byRule, null)).Exit);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(r.UserB, "/api/hrm/my/payslip-password", new { password = "alpha-alpha-alpha-1" }, Ct)).Status);
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_28_FR_XM_05_a_regeneration_is_a_new_version_the_old_one_stays_and_no_payslip_is_ever_changed_or_deleted()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        var first = await r.SlipAsync(r.A);

        // Asking again without "regenerate" makes nothing new; with it, one employee gets version 2 and version 1 is superseded, not deleted.
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where pay_run_id = $1", Ct, r.Run));
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync(body: new { regenerate = true, employmentId = r.A })).Status);
        await r.JobsAsync();
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where pay_run_id = $1", Ct, r.Run));
        Assert.Equal("superseded", await _h.ScalarAsync<string>("select status from hrm.payslips where id = $1", Ct, first));
        var second = await r.SlipAsync(r.A);
        Assert.NotEqual(first, second);
        Assert.Equal(2, await _h.ScalarAsync<int>("select version from hrm.payslips where id = $1", Ct, second));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where employment_id = $1 and status = 'generated'", Ct, r.A));

        // The employee's list shows only the current version; the older one can still be opened by id (the PDF is kept).
        Assert.Equal(1, PayslipRig.Items(await _h.GetAsync(r.UserA, "/api/hrm/my/payslips", Ct)).GetArrayLength());
        Assert.Equal(0, (await PayslipRig.ReadAsync(await r.BytesAsync(r.UserA, first), null)).Exit);

        // Nobody changes or deletes a payslip: the database refuses, whoever asks.
        await using var owner = await _h.OwnerAsync(null, Ct);
        var change = await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(owner, "update hrm.payslips set file_checksum = 'x' where id = $1", Ct, second));
        Assert.Equal("ck_payslip_immutable", Assert.IsType<PostgresException>(change).ConstraintName);
        var delete = await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(owner, "delete from hrm.payslips where id = $1", Ct, first));
        Assert.Equal("ck_payslip_immutable", Assert.IsType<PostgresException>(delete).ConstraintName);
        var log = await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(owner, "delete from hrm.payslip_deliveries where payslip_id = $1", Ct, first));
        Assert.Contains("append-only", log.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S140b_FR_XM_05_the_database_refuses_a_payslip_for_a_run_that_is_not_locked()
    {
        var r = await PayslipRig.CreateAsync(_h, fx, lockRun: false);
        var calculated = await r.CalculatedRunAsync();
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, calculated, r.A);
        await using var owner = await _h.OwnerAsync(null, Ct);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => AccessHarness.ExecAsync(owner, """
            insert into hrm.payslips (id, company_id, result_id, employment_id, pay_run_id, pay_period_id, version, language, file_id, file_checksum, generated_at, generated_by, status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), r.company_id, r.id, r.employment_id, r.pay_run_id, r.pay_period_id, 1, 'en', gen_random_uuid(), 'x', now(), r.created_by, 'generated', now(), r.created_by, now(), r.created_by, 1
            from hrm.pay_results r where r.id = $1
            """, Ct, result));
        Assert.Equal("ck_payslip_immutable", Assert.IsType<PostgresException>(refused).ConstraintName);
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_28_the_notice_is_queued_once_resent_on_request_logged_and_never_carries_an_amount()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, r.B); // nobody to tell: logged as skipped
        Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
        await r.JobsAsync();
        var slip = await r.SlipAsync(r.A);
        var slipB = await r.SlipAsync(r.B);
        Assert.Equal("skipped", await _h.ScalarAsync<string>("select status from hrm.payslip_deliveries where payslip_id = $1", Ct, slipB));
        Assert.Equal("errors.hrm.payslip.no_user", await _h.ScalarAsync<string>("select reason from hrm.payslip_deliveries where payslip_id = $1", Ct, slipB));

        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payslip_deliveries where payslip_id = $1 and channel = 'email' and status = 'queued' and attempt = 1", Ct, slip));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.payslip.available' and aggregate_id = $1", Ct, slip));
        var resend = await _h.PostAsync(r.Officer, $"{Slip}/{slip}/resend", null, Ct);
        Assert.Equal(HttpStatusCode.OK, resend.Status);
        Assert.Equal(2, resend.Json.GetProperty("attempt").GetInt32());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.payslip.available' and aggregate_id = $1", Ct, slip));
        var detail = await _h.GetAsync(r.UserA, $"{Slip}/{slip}", Ct);
        Assert.Equal(2, detail.Json.GetProperty("deliveries").GetArrayLength());

        // No salary figure travels in the event: not the net, the gross or the run's totals.
        var net = await r.Pay.NetAsync(r.Run, r.A);
        var payload = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.payslip.available' and aggregate_id = $1 order by occurred_at limit 1", Ct, slip);
        Assert.DoesNotContain(net.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), payload, StringComparison.Ordinal);
        Assert.DoesNotContain("net", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("amount", payload, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.UserA, $"{Slip}/{slip}/resend", null, Ct)).Status);
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_28_no_payslip_without_an_active_template_and_the_payslip_data_is_not_a_back_door_to_salaries()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update doc.templates set is_active = false where code = 'payslip' and company_id is null", Ct);
        try
        {
            var refused = await r.GenerateAsync();
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Equal("errors.hrm.payslip.no_template", refused.Json.GetProperty("title").GetString());
        }
        finally
        {
            await _h.ExecAsync("update doc.templates set is_active = true where code = 'payslip' and company_id is null", Ct);
        }

        // The template service itself never prints a payslip for a caller: only the generator's own call loads one (a record id and a template id from outside return nothing).
        var template = await _h.ScalarAsync<Guid>("select id from doc.templates where code = 'payslip' and company_id is null and language = 'en'", Ct);
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, r.Run, r.A);
        var asked = await _h.PostAsync(r.Officer, "/api/doc/templates/generate", new { templateId = template, ownerId = result }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, asked.Status);
    }
}
