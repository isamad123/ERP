using System.Net;
using System.Text.RegularExpressions;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Tenancy.Isolation;
using Erp.Kernel.Api.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.SupportAccess;

/// <summary>
/// Vendor support grants (slice S1.63b, Build items 10 and 11; FR-KRN-TEN-12, FR-ADM-SEC-09, FR-XM-32): the vendor asks on the console, the customer's administrator
/// approves in the customer's own application, the vendor opens the grant for a short read-only token of that customer's host. The grant reads only its areas, never
/// salary or restricted fields, never writes, never reaches another customer, and ends at once when revoked or past its end. Both sides record every use.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-TEN-12")]
public sealed partial class SupportGrantTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A salary-class amount no other test writes: no answer under a grant may hold it.</summary>
    private const decimal SalaryMarker = 987654.3217m;

    private sealed record Rig(PlatformHarness Console, AccessHarness Customer, PlatformPerson Vendor, Guid Admin, Guid PayGroup, Guid Separation, string RestrictedMarker)
    {
        public string Host => TenancyFixture.HostOf(Customer.Code);
    }

    /// <summary>
    /// A customer with a pay group whose approval threshold (salary class) and a leaver whose rehire note (restricted class) are distinctive values, a console host on
    /// the real access engine, a vendor support person and a customer administrator.
    /// </summary>
    private async Task<Rig> RigAsync()
    {
        var customer = await AccessHarness.ForTenantAsync(fx, "sg");
        var console = await PlatformHarness.StartAsync(fx, Ct, realAccess: true, filesRoot: customer.FilesRoot);
        var vendor = await console.PersonAsync(PlatformRoles.Support, Ct);
        var admin = await customer.UserAsync(Ct, null, "tenant_admin");
        var hr = await customer.UserAsync(Ct, null, "hr_admin");
        var company = await customer.DefaultCompanyAsync(Ct);
        var hired = await customer.PostAsync(hr, "/api/hrm/employments", EmploymentTestSupport.HireBody(company, await customer.PlaceAsync(company, Ct),
            newPerson: new { firstName = "Leaver" + Guid.NewGuid().ToString("N")[^8..], gender = "unspecified" }, joining: "2024-01-01"), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("employment").GetProperty("id").GetGuid();
        var group = Guid.CreateVersion7();
        var separation = Guid.CreateVersion7();
        var restricted = "ZqRehire" + Guid.NewGuid().ToString("N")[^10..];
        await using (var owner = await customer.OwnerAsync(ct: Ct))
        {
            await TenancyFixture.ExecAsync(owner, """
                insert into hrm.pay_groups (id, company_id, code, name_i18n, frequency, currency_code, tax_year_start_month, approval_threshold, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, '{"en":"Support group","ur":"سپورٹ گروپ"}'::jsonb, 'monthly', 'PKR', 7, $4, now(), $5, now(), $5)
                """, Ct, group, company, "SG" + group.ToString("N")[^10..], SalaryMarker, BaselineSeed.SystemUserId);
            await TenancyFixture.ExecAsync(owner, """
                insert into hrm.separations (id, company_id, employment_id, kind, submitted_on, notice_period_days, last_working_day, status, accepted_at, rehire_note,
                    created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, id, 'retirement', current_date, 0, current_date + 30, 'accepted', now(), $3, now(), $4, now(), $4, 1 from hrm.employments where id = $2
                """, Ct, separation, employment, restricted, BaselineSeed.SystemUserId);
        }

        return new Rig(console, customer, vendor, admin, group, separation, restricted);
    }

    private static async Task<Guid> AskAsync(Rig rig, int minutes = 60, params string[] areas)
    {
        var asked = await rig.Console.PostConsoleAsync($"/api/platform/customers/{rig.Customer.Code}/support-grants",
            new { areas = areas.Length > 0 ? areas : ["configuration", "hrm"], reason = "TEST: customer reports a wrong pay group set-up", durationMinutes = minutes }, rig.Vendor.AccessToken, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        return asked.Json.GetProperty("id").GetGuid();
    }

    private static Task<Answer> DecideAsync(Rig rig, Guid user, Guid grant, string action) =>
        rig.Console.PostAsync(rig.Host, $"/api/iam/support-grants/{grant}/{action}", new { note = "TEST" }, rig.Customer.Token(user), Ct);

    private static async Task<string> OpenAsync(Rig rig, Guid grant)
    {
        var opened = await rig.Console.PostConsoleAsync($"/api/platform/support-grants/{grant}/open", null, rig.Vendor.AccessToken, Ct);
        Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
        Assert.Equal(rig.Host, opened.Text("host"));
        return opened.Text("token")!;
    }

    private static async Task<long> CountAsync(NpgsqlConnection c, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, c);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-SEC-09")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_KRN_TEN_12_S163b_a_grant_is_asked_approved_by_the_customer_read_only_audited_on_both_sides_and_ends_at_a_revoke()
    {
        var rig = await RigAsync();
        await using var _ = rig.Console;
        var grant = await AskAsync(rig);

        // The customer sees the request with the vendor's verified instruction; the people who decide support access are told.
        var list = await rig.Console.GetAsync(rig.Host, "/api/iam/support-grants", rig.Customer.Token(rig.Admin), Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var row = list.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == grant);
        Assert.Equal("requested", row.GetProperty("status").GetString());
        Assert.True(row.GetProperty("instructionVerified").GetBoolean());
        await using (var owner = await rig.Customer.OwnerAsync(ct: Ct))
        {
            Assert.Equal(1L, await CountAsync(owner, "select count(*) from iam.outbox_messages where event_type = $1 and aggregate_id = $2 and payload->'recipients' @> to_jsonb($3::text)",
                SupportGrantCodes.EventRequested, grant, rig.Admin.ToString()));
        }

        // Not open before approval; the vendor person cannot approve their own request through an account of the customer with the same address.
        var early = await rig.Console.PostConsoleAsync($"/api/platform/support-grants/{grant}/open", null, rig.Vendor.AccessToken, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        var twin = await rig.Customer.UserAsync(Ct, null, "tenant_admin");
        await using (var owner = await rig.Customer.OwnerAsync(ct: Ct))
        {
            await TenancyFixture.ExecAsync(owner, "update iam.users set email = $2 where id = $1", Ct, twin, rig.Vendor.Email);
        }

        var own = await DecideAsync(rig, twin, grant, "approve");
        Assert.Equal(HttpStatusCode.Conflict, own.Status);
        Assert.Equal(SupportGrantCodes.ErrorOwnRequest, own.Text("title"));

        // A person without the decide permission cannot approve.
        var plain = await rig.Customer.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(rig, plain, grant, "approve")).Status);

        var approved = await DecideAsync(rig, rig.Admin, grant, "approve");
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", approved.Text("status"));
        var token = await OpenAsync(rig, grant);

        // The session: who is in, read only, its areas.
        var me = await rig.Console.GetAsync(rig.Host, "/api/kernel/me", token, Ct);
        Assert.True(me.Status == HttpStatusCode.OK, me.Body);
        Assert.Equal(grant, me.Json.GetProperty("support").GetProperty("grantId").GetGuid());

        // Reads of its areas answer, without restricted fields (the leaver is listed, the rehire note is not); a table whose read is sensitive (every salary-class
        // table's is) is not read at all.
        var leavers = await rig.Console.GetAsync(rig.Host, "/api/hrm/separations", token, Ct);
        Assert.True(leavers.Status == HttpStatusCode.OK, leavers.Body);
        Assert.Contains(rig.Separation.ToString(), leavers.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(rig.RestrictedMarker, leavers.Body, StringComparison.Ordinal);
        var one = await rig.Console.GetAsync(rig.Host, $"/api/hrm/separations/{rig.Separation}", token, Ct);
        Assert.True(one.Status == HttpStatusCode.OK, one.Body);
        Assert.DoesNotContain(rig.RestrictedMarker, one.Body, StringComparison.Ordinal);
        var groups = await rig.Console.GetAsync(rig.Host, "/api/hrm/pay-groups", token, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, groups.Status);

        // Review S1.98 M1 (R-3020): what the vendor's person looked at stands in the auditor's list under their name, as support, never as the system.
        var people = await rig.Console.GetAsync(rig.Host, "/api/hrm/persons", token, Ct);
        Assert.True(people.Status == HttpStatusCode.OK, people.Body);
        var auditor = await rig.Customer.UserAsync(Ct, null, "auditor");
        var looks = await rig.Console.GetAsync(rig.Host, $"/api/aud/access-log?userId={grant}", rig.Customer.Token(auditor), Ct);
        Assert.True(looks.Status == HttpStatusCode.OK, looks.Body);
        var look = looks.Json.GetProperty("items").EnumerateArray().First();
        Assert.Equal("support", look.GetProperty("actorKind").GetString());
        await using (var owner = await rig.Customer.OwnerAsync(ct: Ct))
        {
            await using var name = new NpgsqlCommand("select platform_user_name from iam.support_grant_mirrors where grant_ref = $1", owner);
            name.Parameters.Add(new NpgsqlParameter { Value = grant });
            Assert.Equal((string?)await name.ExecuteScalarAsync(Ct), look.GetProperty("actorName").GetString());
        }

        // Review H2 (R-762): approval routes keep copies of amounts and people's values, so their records are not on the reviewed list; definitions are.
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.Console.GetAsync(rig.Host, "/api/wf/workflow-instances", token, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.Console.GetAsync(rig.Host, "/api/wf/workflow-history", token, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.Console.GetAsync(rig.Host, "/api/hrm/change-requests", token, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await rig.Console.GetAsync(rig.Host, "/api/wf/workflow-definitions", token, Ct)).Status);
        var settings = await rig.Console.GetAsync(rig.Host, "/api/cfg/settings", token, Ct);
        Assert.True(settings.Status == HttpStatusCode.OK, settings.Body);

        // Never a write, never the identity area, never a file.
        var write = await rig.Console.PostAsync(rig.Host, "/api/hrm/pay-groups", new { code = "X" }, token, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, write.Status);
        Assert.Equal(SupportGrantCodes.ErrorReadOnly, write.Text("title"));
        var users = await rig.Console.GetAsync(rig.Host, "/api/iam/users", token, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, users.Status);
        Assert.Equal(SupportGrantCodes.ErrorOutOfScope, users.Text("title"));
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.Console.GetAsync(rig.Host, $"/api/doc/attachments/{Guid.NewGuid()}/content", token, Ct)).Status);

        // Both sides recorded the use: the customer's security events name the vendor's grant, the platform audit the person; the first use was announced.
        await using (var owner = await rig.Customer.OwnerAsync(ct: Ct))
        {
            Assert.True(await CountAsync(owner, "select count(*) from aud.security_events where event_type = 'support.grant.used' and subject = $1", grant.ToString()) >= 5);
            Assert.Equal(1L, await CountAsync(owner, "select count(*) from iam.outbox_messages where event_type = $1 and aggregate_id = $2", SupportGrantCodes.EventFirstUsed, grant));
        }

        await using (var cp = await rig.Console.OpenControlPlaneAsync(Ct))
        {
            Assert.True(await CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and action = 'platform.support.use'", rig.Vendor.Id) >= 5);
            Assert.Equal(1L, await CountAsync(cp, "select count(*) from cp.support_grants where id = $1 and last_used_at is not null", grant));
        }

        // A revoke by the customer ends it on the next request.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig, rig.Admin, grant, "revoke")).Status);
        var after = await rig.Console.GetAsync(rig.Host, "/api/kernel/me", token, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, after.Status);
        Assert.Equal(SupportGrantCodes.ErrorEnded, after.Text("title"));

        // Review M4: the refused request is recorded on both sides (the customer's security events and the platform audit).
        await using (var owner = await rig.Customer.OwnerAsync(ct: Ct))
        {
            Assert.Equal(1L, await CountAsync(owner, "select count(*) from aud.security_events where event_type = 'support.grant.refused' and subject = $1", grant.ToString()));
        }

        await using (var cp = await rig.Console.OpenControlPlaneAsync(Ct))
        {
            Assert.True(await CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and action = 'platform.support.use' and outcome = 'refused'", rig.Vendor.Id) >= 1);
        }
    }

    /// <summary>Review M3 (R-763): the customer's copy missed the approval (a failed second commit); the list shows the grant open and a revoke still ends it.</summary>
    [Fact]
    [Trait("Requirement", "FR-ADM-SEC-09")]
    public async Task FR_KRN_TEN_12_S163b_a_revoke_follows_the_control_plane_when_the_customers_copy_is_behind()
    {
        var rig = await RigAsync();
        await using var _ = rig.Console;
        var grant = await AskAsync(rig, 30);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig, rig.Admin, grant, "approve")).Status);
        var token = await OpenAsync(rig, grant);
        await using (var owner = await rig.Customer.OwnerAsync(ct: Ct))
        {
            await TenancyFixture.ExecAsync(owner, "update iam.support_grant_mirrors set status = 'requested', expires_at = null where grant_ref = $1", Ct, grant);
        }

        var list = await rig.Console.GetAsync(rig.Host, "/api/iam/support-grants", rig.Customer.Token(rig.Admin), Ct);
        Assert.Equal("approved", list.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == grant).GetProperty("status").GetString());
        var revoked = await DecideAsync(rig, rig.Admin, grant, "revoke");
        Assert.True(revoked.Status == HttpStatusCode.OK, revoked.Body);
        Assert.Equal("revoked", revoked.Text("status"));
        await using (var cp = await rig.Console.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(1L, await CountAsync(cp, "select count(*) from cp.support_grants where id = $1 and status = 'revoked'", grant));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await rig.Console.GetAsync(rig.Host, "/api/kernel/me", token, Ct)).Status);
    }

    [Fact]
    public async Task FR_KRN_TEN_12_S163b_a_grant_for_one_customer_is_refused_on_another_and_ends_at_its_end()
    {
        var rig = await RigAsync();
        await using var _ = rig.Console;
        var other = await rig.Customer.ProvisionAsync("sgb", Ct);
        var grant = await AskAsync(rig, 15);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig, rig.Admin, grant, "approve")).Status);
        var token = await OpenAsync(rig, grant);
        Assert.Equal(HttpStatusCode.OK, (await rig.Console.GetAsync(rig.Host, "/api/kernel/me", token, Ct)).Status);

        // Another customer's host: the token names A, so B refuses it before any grant is looked at.
        var elsewhere = await rig.Console.GetAsync(TenancyFixture.HostOf(other), "/api/kernel/me", token, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, elsewhere.Status);

        // A grant past its end in the control plane is refused on the next request although the token itself is still in date.
        await using (var cp = await rig.Console.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.support_grants set expires_at = $2 where id = $1", Ct, grant, rig.Console.Clock.UtcNow.AddSeconds(-1));
        }

        var ended = await rig.Console.GetAsync(rig.Host, "/api/kernel/me", token, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, ended.Status);
        Assert.Equal(SupportGrantCodes.ErrorEnded, ended.Text("title"));

        // The console no longer opens it, and the vendor's list shows it ended.
        var reopen = await rig.Console.PostConsoleAsync($"/api/platform/support-grants/{grant}/open", null, rig.Vendor.AccessToken, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reopen.Status);
        var vendorList = await rig.Console.GetConsoleAsync($"/api/platform/support-grants?code={rig.Customer.Code}", rig.Vendor.AccessToken, Ct);
        Assert.Equal("expired", vendorList.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == grant).GetProperty("status").GetString());
    }

    [Fact]
    public async Task FR_KRN_TEN_12_S163b_the_reminder_job_marks_ended_grants_and_announces_an_ending_one_once()
    {
        var rig = await RigAsync();
        await using var _ = rig.Console;
        var ending = await AskAsync(rig, 15);
        var ended = await AskAsync(rig, 15);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig, rig.Admin, ending, "approve")).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig, rig.Admin, ended, "approve")).Status);

        var clock = new TestClock();
        await using var jobs = await JobRig.ForExistingAsync(fx, rig.Customer.Code, clock, Ct);
        await jobs.ExecAsync("update iam.support_grant_mirrors set expires_at = $2 where grant_ref = $1", Ct, null, ending, clock.UtcNow.AddMinutes(20));
        await jobs.ExecAsync("update iam.support_grant_mirrors set expires_at = $2 where grant_ref = $1", Ct, null, ended, clock.UtcNow.AddMinutes(-1));
        var worker = jobs.Worker();
        await jobs.QueueAsync(SupportGrantCodes.ReminderJob, ct: Ct);
        await jobs.RunUntilIdleAsync(worker, Ct);
        await jobs.QueueAsync(SupportGrantCodes.ReminderJob, ct: Ct);
        await jobs.RunUntilIdleAsync(worker, Ct);

        Assert.Equal("expired", await jobs.ScalarAsync<string>("select status from iam.support_grant_mirrors where grant_ref = $1", Ct, null, ended));
        Assert.Equal("approved", await jobs.ScalarAsync<string>("select status from iam.support_grant_mirrors where grant_ref = $1", Ct, null, ending));
        Assert.Equal(1L, await jobs.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, null, SupportGrantCodes.EventExpiring, ending));
        Assert.Equal(0L, await jobs.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, null, SupportGrantCodes.EventExpiring, ended));
    }

    [GeneratedRegex(@"\{(?<name>[^}:]+)(:[^}]*)?\}")]
    private static partial Regex RouteParameter();

    /// <summary>
    /// Build item 11: every read endpoint of the customer's application, asked with a grant over the configuration and HR areas, never answers the seeded salary-class
    /// amount or restricted note and never fails with a server error (a refusal, a missing record or a bad request is fine).
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-ADM-SEC-09")]
    public async Task FR_KRN_TEN_12_S163b_no_read_endpoint_reveals_a_salary_or_restricted_value_under_a_grant()
    {
        var rig = await RigAsync();
        await using var _ = rig.Console;
        var grant = await AskAsync(rig, 120);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rig, rig.Admin, grant, "approve")).Status);
        var token = await OpenAsync(rig, grant);

        var reads = EndpointInventory.Read(rig.Console.App)
            .Where(e => e.Method is "GET" && e.Pattern.StartsWith("/api/", StringComparison.Ordinal) && !e.Pattern.StartsWith("/api/platform", StringComparison.Ordinal)
                && !e.Pattern.StartsWith("/api/public", StringComparison.Ordinal) && !e.Anonymous)
            .Select(e => e.Pattern).Distinct(StringComparer.Ordinal).ToList();
        Assert.True(reads.Count > 100, $"only {reads.Count} read endpoints were found");
        var failures = new List<string>();
        var answered = 0;
        foreach (var pattern in reads)
        {
            var path = RouteParameter().Replace(pattern, m => m.Value.Contains(":guid", StringComparison.Ordinal) || m.Groups["name"].Value.EndsWith("id", StringComparison.OrdinalIgnoreCase)
                ? (pattern.Contains("pay-groups", StringComparison.Ordinal) ? rig.PayGroup.ToString()
                    : pattern.Contains("separations", StringComparison.Ordinal) ? rig.Separation.ToString() : Guid.NewGuid().ToString())
                : m.Value.Contains(":int", StringComparison.Ordinal) ? "2026" : "test");
            var answer = await rig.Console.GetAsync(rig.Host, path, token, Ct);
            answered += answer.Status == HttpStatusCode.OK ? 1 : 0;
            if ((int)answer.Status >= 500 || answer.Body.Contains("987654", StringComparison.Ordinal) || answer.Body.Contains(rig.RestrictedMarker, StringComparison.Ordinal))
            {
                failures.Add($"{(int)answer.Status} {path}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.True(answered >= 50, $"only {answered} of {reads.Count} reads answered under the grant: the probe would prove nothing");
    }

    /// <summary>R-762: the support gate's path rule (whole segments; no file, reveal, export or identity path).</summary>
    [Theory]
    [Trait("Requirement", "FR-KRN-TEN-12")]
    [InlineData("/api/kernel/me", true)]
    [InlineData("/api/cfg/settings", true)]
    [InlineData("/api/hrm/separations", true)]
    [InlineData("/api/hrm/metrics", true)]
    [InlineData("/api/iam/users", false)]
    [InlineData("/api/iam", false)]
    [InlineData("/API/IAM/support-grants", false)]
    [InlineData("/api/platform/me", false)]
    [InlineData("/api/hrm/me/profile", false)]
    [InlineData("/api/hrm/my/payslips", false)]
    [InlineData("/api/itg/exports", false)]
    [InlineData("/api/doc/attachments/1/content", false)]
    [InlineData("/api/hrm/employments/1/bank-accounts/2/reveal", false)]
    [InlineData("/api/hrm/letters/1/pdf", false)]
    [InlineData("/index.html", false)]
    public void FR_KRN_TEN_12_the_support_gate_reads_only_its_paths(string path, bool allowed) =>
        Assert.Equal(allowed, SupportGrantGate.InScope(path));

    /// <summary>
    /// Review M2 (R-762): every read permission a grant's areas could reach is decided: on a module's reviewed list of what support may read, or excluded with a
    /// reason. A new read permission fails here until somebody decides; until then a grant never holds it (fail closed).
    /// </summary>
    [Fact]
    public async Task FR_KRN_TEN_12_S163b_every_read_permission_is_decided_for_support()
    {
        var customer = await AccessHarness.ForTenantAsync(fx, "sg");
        var lists = new[] { Kernel.Infrastructure.Access.KernelSupportReadable.List, Hrm.Infrastructure.Access.HrmSupportReadable.List };
        var readable = lists.SelectMany(l => l.Readable).ToList();
        var excluded = lists.SelectMany(l => l.Excluded.Keys).ToList();
        Assert.Equal(readable.Count, readable.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(readable.Intersect(excluded, StringComparer.Ordinal));
        Assert.All(lists.SelectMany(l => l.Excluded), e => Assert.False(string.IsNullOrWhiteSpace(e.Value), e.Key));
        var modules = Kernel.Infrastructure.Access.SupportGrantRuntime.ConfigurationModules.Append("hrm").ToArray();
        var reads = new List<(string Code, bool Sensitive)>();
        await using (var owner = await customer.OwnerAsync(ct: Ct))
        await using (var command = new NpgsqlCommand("select code, is_sensitive from iam.permissions where module_id = any($1) and code like '%.read' and retired_at is null", owner))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = modules });
            await using var r = await command.ExecuteReaderAsync(Ct);
            while (await r.ReadAsync(Ct))
            {
                reads.Add((r.GetString(0), r.GetBoolean(1)));
            }
        }

        var undecided = reads.Where(p => !p.Sensitive && !readable.Contains(p.Code) && !excluded.Contains(p.Code)).Select(p => p.Code).ToList();
        Assert.True(undecided.Count == 0, "not decided for support: " + string.Join(", ", undecided));
        var sensitiveListed = reads.Where(p => p.Sensitive && readable.Contains(p.Code)).Select(p => p.Code).ToList();
        Assert.True(sensitiveListed.Count == 0, "sensitive but listed as readable: " + string.Join(", ", sensitiveListed));
        var unknown = readable.Concat(excluded).Except(reads.Select(p => p.Code), StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "listed but not a permission: " + string.Join(", ", unknown));
    }
}
