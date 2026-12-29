using System.Net;
using System.Net.Http.Json;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Access;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// Slice S1.74a (CR-164, R-1264; FR-ADM-SEC-03): security alert rules through the API and the real worker: a rule tells its people when its kind of security event
/// happens, once per run and never again for the same events; rules are checked, ended and never deleted; only holders of the permissions read or change them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SecurityAlertTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] TenantAdmin = ["tenant_admin"];
    private static readonly string[] Branches = ["org.branches.read"];
    private static readonly string[] Companies = ["org.companies.read", "org.branches.read"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_ADM_SEC_03_repeated_failures_and_permission_changes_notify_the_named_people_once()
    {
        var code = await _h.ProvisionAsync("sa", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var watcher = await _h.UserAsync(Ct, code);
        var failures = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new
        {
            code = "failures", name = "Repeated sign-in failures", kind = SecurityAlertKinds.RepeatedFailures, threshold = 3, windowMinutes = 10, recipientUserIds = new[] { watcher },
        }, Ct, code);
        Assert.Equal(HttpStatusCode.Created, failures.Status);
        var permissions = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new
        {
            code = "perms", name = "Role permission changes", kind = SecurityAlertKinds.PermissionChange, recipientRoleCodes = TenantAdmin,
        }, Ct, code);
        Assert.Equal(HttpStatusCode.Created, permissions.Status);

        // Review S1.98 L5 (R-3030): the list says how many people an alert reaches today, by the job's own rule: none when its only person's account is switched off.
        await using (var owner = await _h.OwnerAsync(code, Ct))
        {
            async Task<int> ReachesAsync(string rule) => (await _h.GetAsync(admin, "/api/iam/security-alert-rules", Ct, code)).Json.GetProperty("items").EnumerateArray()
                .Single(r => r.GetProperty("code").GetString() == rule).GetProperty("reaches").GetInt32();
            Assert.Equal(1, await ReachesAsync("failures"));
            Assert.True(await ReachesAsync("perms") >= 1);
            await AccessHarness.ExecAsync(owner, "update iam.users set status = 'disabled' where id = $1", Ct, watcher);
            Assert.Equal(0, await ReachesAsync("failures"));
            await AccessHarness.ExecAsync(owner, "update iam.users set status = 'active' where id = $1", Ct, watcher);
        }

        // Three failed sign-ins for one login, and one change of a role's permissions.
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        using (var anonymous = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(code)))
        {
            for (var i = 0; i < 3; i++)
            {
                using var refused = await anonymous.PostAsJsonAsync("/api/iam/auth/sign-in", new { login = "nobody-" + code, password = "wrong password " + i }, Ct);
                Assert.False(refused.IsSuccessStatusCode);
            }
        }

        var role = await _h.RoleAsync(Ct, ["org.companies.read"], code: code);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"/api/iam/roles/{role}/permissions", new { permissions = Branches, reason = "test" }, Ct, code)).Status);

        await using var rig = await JobRig.ForExistingAsync(fx, code, _h.Clock, Ct);
        _h.Clock.Advance(Erp.Kernel.Infrastructure.Access.SecurityAlertJob.ReadLag + TimeSpan.FromSeconds(5)); // the job reads up to ReadLag ago (review S1.74a1 M5)
        await RunAsync(rig);
        Assert.Equal(1L, await rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1 and payload ->> 'kind' = $2 and payload -> 'recipients' ? $3",
            Ct, null, SecurityAlertKinds.Event, SecurityAlertKinds.RepeatedFailures, watcher.ToString()));
        Assert.Equal(1L, await rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1 and payload ->> 'kind' = $2 and payload -> 'recipients' ? $3",
            Ct, null, SecurityAlertKinds.Event, SecurityAlertKinds.PermissionChange, admin.ToString()));
        // The notice holds facts only: the rule's name, its kind and the count; never the login or an address.
        var payload = await rig.ScalarAsync<string>("select payload::text from iam.outbox_messages where event_type = $1 and payload ->> 'kind' = $2", Ct, null, SecurityAlertKinds.Event, SecurityAlertKinds.RepeatedFailures);
        Assert.DoesNotContain("nobody-", payload, StringComparison.Ordinal);

        // A second run finds nothing new.
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(rig);
        Assert.Equal(2L, await rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1", Ct, null, SecurityAlertKinds.Event));

        // Review S1.74a1 M5: an event stamped just before a run (its transaction may still be open then) is not passed over: the run leaves it, a later run reads it once.
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"/api/iam/roles/{role}/permissions", new { permissions = Companies, reason = "test" }, Ct, code)).Status);
        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        await RunAsync(rig);
        Assert.Equal(2L, await rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1", Ct, null, SecurityAlertKinds.Event));
        _h.Clock.Advance(Erp.Kernel.Infrastructure.Access.SecurityAlertJob.ReadLag);
        await RunAsync(rig);
        Assert.Equal(3L, await rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1", Ct, null, SecurityAlertKinds.Event));
        _h.Clock.Advance(Erp.Kernel.Infrastructure.Access.SecurityAlertJob.ReadLag);
        await RunAsync(rig);
        Assert.Equal(3L, await rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1", Ct, null, SecurityAlertKinds.Event));
    }

    [Trait("Requirement", "FR-HRM-PRV-05")]
    [Fact]
    public async Task FR_HRM_PRV_05_many_looks_at_other_peoples_evidence_on_one_day_tell_the_named_people_once()
    {
        var code = await _h.ProvisionAsync("sc", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var (viewer, second) = (await _h.UserAsync(Ct, code), await _h.UserAsync(Ct, code));
        var bad = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new { code = "looks", name = "Many looks", kind = SecurityAlertKinds.EvidenceAccess, recipientUserIds = new[] { admin } }, Ct, code);
        Assert.Contains("errors.security_alerts.threshold_invalid", bad.Body, StringComparison.Ordinal);
        var rule = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new { code = "looks", name = "Many looks", kind = SecurityAlertKinds.EvidenceAccess, threshold = 3, recipientUserIds = new[] { admin } }, Ct, code);
        Assert.True(rule.Status == HttpStatusCode.Created, rule.Body);

        // Noon of the next day (UTC), so the looks of the test lie on one day.
        _h.Clock.Advance(new DateTimeOffset(_h.Clock.UtcNow.UtcDateTime.Date.AddDays(1).AddHours(12), TimeSpan.Zero) - _h.Clock.UtcNow);
        await using var owner = await _h.OwnerAsync(code, Ct);
        async Task LookAsync(Guid who, string what, string field, string? scope, Guid? entity = null, int rows = 1)
        {
            _h.Clock.Advance(TimeSpan.FromSeconds(1));
            await AccessHarness.ExecAsync(owner, """
                insert into aud.access_log (id, occurred_at, actor_user_id, entity_type, entity_id, fields, action, row_count, view_scope, created_at, created_by)
                values (gen_random_uuid(), $1, $2, $3, $4, array[$5::text], 'view', $7, $6::text, $1, $2)
                """, Ct, _h.Clock.UtcNow, who, what, entity ?? (object)DBNull.Value, field, scope ?? (object)DBNull.Value, rows);
        }

        async Task<Guid> FileAsync(string owned, Guid by)
        {
            var id = Guid.CreateVersion7();
            await AccessHarness.ExecAsync(owner, """
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, status, is_sensitive, version_no, legal_hold, key_version, created_at, created_by, updated_at, updated_by)
                values ($1, (select id from org.companies limit 1), $2, $3, 'TEST.jpg', 'image/jpeg', 1, 'x', 'x' || $1::text, 'clean', true, 1, false, 1, now(), $4, now(), $4)
                """, Ct, id, owned, Guid.CreateVersion7(), by);
            return id;
        }

        await using var rig = await JobRig.ForExistingAsync(fx, code, _h.Clock, Ct);
        Task<long> ToldAsync() => rig.ScalarAsync<long>("select count(*) from iam.outbox_messages where event_type = $1 and payload ->> 'kind' = $2 and payload -> 'recipients' ? $3 and payload ->> 'count' = '1'",
            Ct, null, SecurityAlertKinds.Event, SecurityAlertKinds.EvidenceAccess, admin.ToString());
        async Task CheckAsync()
        {
            _h.Clock.Advance(Erp.Kernel.Infrastructure.Access.SecurityAlertJob.ReadLag + TimeSpan.FromSeconds(1));
            await RunAsync(rig);
        }

        // One's own positions, a look that showed none or found nothing, a trial of the rules that shows counts only, one's own uploads and files that are no evidence do not count; nor do two people together.
        for (var i = 0; i < 4; i++)
        {
            await LookAsync(viewer, "hrm.location_evidence", "position", null);
            await LookAsync(viewer, "hrm.location_evidence", "result", "view=journey");
            await LookAsync(viewer, "hrm.trail_points", "position", "view=trail", rows: 0);
            await LookAsync(viewer, "hrm.location_evidence", "position", "company=x;precision=" + Erp.Hrm.Infrastructure.Attendance.Location.LocationSimulator.Precision, rows: 40);
            await LookAsync(viewer, "doc.files", "content", null, await FileAsync("hrm.tasks", viewer));
            await LookAsync(viewer, "doc.files", "content", null, await FileAsync("hrm.employee_documents", second));
        }

        await LookAsync(viewer, "hrm.location_evidence", "grid_cell", "precision=grid");
        await LookAsync(viewer, "hrm.trail_points", "route", "view=trail_team");
        await LookAsync(second, "hrm.location_evidence", "position", "precision=exact");
        await CheckAsync();
        Assert.Equal(0L, await ToldAsync());

        // The third look reaches the number, whether a run has come between; the looks after it tell nobody again that day.
        await LookAsync(viewer, "doc.files", "content", null, await FileAsync("hrm.tasks", second));
        await CheckAsync();
        Assert.Equal(1L, await ToldAsync());
        await LookAsync(viewer, "hrm.location_evidence", "position", "precision=exact");
        await CheckAsync();
        Assert.Equal(1L, await ToldAsync());

        // The next day counts from nothing.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await LookAsync(viewer, "hrm.location_evidence", "position", "precision=exact");
        await LookAsync(viewer, "hrm.location_evidence", "position", "precision=exact");
        await CheckAsync();
        Assert.Equal(1L, await ToldAsync());
        await LookAsync(viewer, "hrm.location_evidence", "position", "precision=exact");
        await CheckAsync();
        Assert.Equal(2L, await ToldAsync());
    }

    [Fact]
    public async Task FR_ADM_SEC_03_rules_are_checked_ended_never_deleted_and_only_for_the_permission_holders()
    {
        var code = await _h.ProvisionAsync("sb", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var plain = await _h.UserAsync(Ct, code);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, "/api/iam/security-alert-rules", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, "/api/iam/security-alert-rules", new { code = "x", name = "x", kind = SecurityAlertKinds.NewAdmin, recipientUserIds = new[] { plain } }, Ct, code)).Status);

        var bad = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new { code = "x", name = "x", kind = SecurityAlertKinds.RepeatedFailures, threshold = 1, windowMinutes = 5, recipientUserIds = new[] { admin } }, Ct, code);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("errors.security_alerts.threshold_invalid", bad.Body, StringComparison.Ordinal);
        var unknown = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new { code = "x", name = "x", kind = SecurityAlertKinds.NewAdmin, recipientUserIds = new[] { Guid.CreateVersion7() } }, Ct, code);
        Assert.Contains("errors.security_alerts.recipients_invalid", unknown.Body, StringComparison.Ordinal);

        var created = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new { code = "exports", name = "Large exports", kind = SecurityAlertKinds.BulkExport, threshold = 1000, recipientRoleCodes = TenantAdmin }, Ct, code);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Json.GetProperty("id").GetGuid();
        var duplicate = await _h.PostAsync(admin, "/api/iam/security-alert-rules", new { code = "EXPORTS", name = "Again", kind = SecurityAlertKinds.NewAdmin, recipientUserIds = new[] { admin } }, Ct, code);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(admin, $"/api/iam/security-alert-rules/{id}", new { threshold = 500, recipientUserIds = new[] { plain }, rowVersion = 1 }, Ct, code)).Status);
        // Review S1.74a1 L6: the rule's people are told it changed (the changer is not told of their own change).
        await using (var owner = await _h.OwnerAsync(code, Ct))
        {
            Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.outbox_messages where event_type = $1 and payload -> 'recipients' ? $2",
                Ct, SecurityAlertKinds.RuleChangedEvent, plain.ToString()));
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.outbox_messages where event_type = $1 and payload -> 'recipients' ? $2",
                Ct, SecurityAlertKinds.RuleChangedEvent, admin.ToString()));
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, $"/api/iam/security-alert-rules/{id}", new { kind = SecurityAlertKinds.NewAdmin, rowVersion = 2 }, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"/api/iam/security-alert-rules/{id}/end", null, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(admin, $"/api/iam/security-alert-rules/{id}", new { threshold = 10, rowVersion = 3 }, Ct, code)).Status);
        var list = await _h.GetAsync(admin, "/api/iam/security-alert-rules", Ct, code);
        Assert.Contains("\"endedAt\"", list.Body, StringComparison.Ordinal);
        // Every change of the administrator is in the change log under the rule's table: added, changed, ended; and, since review L6, each notice to the
        // rule's people (when it changed and when it ended) is logged there too, naming whom it told.
        Assert.Equal(5L, await CountInAsync(code, id, admin));
        await using (var c = await _h.OwnerAsync(code, Ct))
        {
            Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(c, """
                select count(*) from aud.change_log where entity_type = 'iam.security_alert_rules' and entity_id = $1
                  and changes @> jsonb_build_array(jsonb_build_object('field', 'event', 'after', $2::text))
                """, Ct, id, SecurityAlertKinds.RuleChangedEvent));
        }
    }

    private async Task<long> CountInAsync(string code, Guid id, Guid actor)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<long>(c, "select count(*) from aud.change_log where entity_type = 'iam.security_alert_rules' and entity_id = $1 and actor_user_id = $2", Ct, id, actor);
    }

    private static async Task RunAsync(JobRig rig)
    {
        await rig.QueueAsync(SecurityAlertKinds.Job, ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
    }
}
