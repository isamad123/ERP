using System.Security.Claims;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Api.Audit;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.Audit;

/// <summary>
/// Slice S1.74a (CR-164): archival of the audit log (FR-KRN-AUD-05, R-1268) and changes made through AI (FR-KRN-AUD-06, R-1269), on customers of their own.
/// A customer's chain is rebuilt from the start with entries dated in old months (the owner empties the log with its triggers off, then the real append function writes
/// the chain), so archival, verification and the guarded drop run against a real chain, a real file store and the real functions.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AuditArchiveTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private string _files = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _files = fx.TempFile("archives-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_files);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_KRN_AUD_05_old_months_are_archived_verified_and_removed_while_the_live_chain_still_verifies()
    {
        var code = await _h.ProvisionAsync("ar", Ct);
        var now = DateTimeOffset.UtcNow;
        var old = FirstOfMonth(now).AddMonths(-15);
        var older = FirstOfMonth(now).AddMonths(-16);
        await RebuildChainAsync(code, [older.AddDays(2), older.AddDays(2).AddHours(1), old.AddDays(5), now.AddMinutes(-1)]);
        await AccessRowAsync(code, old.AddDays(6));

        var archives = await ArchivesAsync(code);
        var run = await archives.RunAsync(BaselineSeed.SystemUserId, Ct);
        Assert.True(run.Dropped > 0, string.Join("; ", run.Messages));
        Assert.DoesNotContain(run.Messages, m => m.Contains("not verified", StringComparison.Ordinal));

        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        // The archived months are gone from the live log; the current month is untouched.
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.change_log where occurred_at < $1", Ct, FirstOfMonth(now).AddMonths(-12)));
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.access_log where occurred_at < $1", Ct, FirstOfMonth(now).AddMonths(-12)));
        Assert.True(await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.change_log where occurred_at >= $1", Ct, FirstOfMonth(now)) >= 1);
        var olderArchive = await AccessHarness.ScalarAsync<long>(rw, "select row_count from aud.archives where table_name = 'change_log' and month = $1", Ct, DateOnly.FromDateTime(older.UtcDateTime));
        Assert.Equal(2L, olderArchive);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(rw, "select row_count from aud.archives where table_name = 'access_log' and month = $1", Ct, DateOnly.FromDateTime(old.UtcDateTime)));
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.archives where dropped_at is not null and verified_at is null", Ct));
        // The archive file is on legal hold, so no retention ever deletes it.
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from doc.files where owner_type = 'aud.archives' and not legal_hold", Ct));

        // The live chain links to the last archived row: the verifier takes that hash from the archive and finds the log intact.
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var live = await ChainVerifier.VerifyAsync(rw, null, DateOnly.FromDateTime(FirstOfMonth(now).AddMonths(-13).UtcDateTime), today, markVerified: false, _h.Clock, Ct);
        Assert.True(live.Intact, string.Join(Environment.NewLine, live.Findings));

        // Every archive verifies again on demand, and a second run finds nothing more to do.
        foreach (var archive in await archives.ListAsync(Ct))
        {
            var check = await archives.VerifyAsync(archive.Id, Ct);
            Assert.True(check.Ok, $"{archive.Table} {archive.Month}: {string.Join(", ", check.Problems)}");
        }

        var again = await archives.RunAsync(BaselineSeed.SystemUserId, Ct);
        Assert.Equal(0, again.Archived);
        Assert.Equal(0, again.Dropped);
    }

    [Fact]
    public async Task FR_KRN_AUD_05_a_changed_archive_file_or_a_changed_row_is_found_and_the_month_is_never_dropped_unverified()
    {
        var code = await _h.ProvisionAsync("at", Ct);
        var now = DateTimeOffset.UtcNow;
        var old = FirstOfMonth(now).AddMonths(-14);
        await RebuildChainAsync(code, [old.AddDays(1), old.AddDays(3), now.AddMinutes(-1)]);
        var month = DateOnly.FromDateTime(old.UtcDateTime);

        // A row of the old month is changed in place before archival: the archive does not verify, the job stops and the month stays live.
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                alter table aud.change_log disable trigger user;
                update aud.change_log set changes = '[{"field":"code","after":"forged"}]' where occurred_at < date_trunc('month', now()) - interval '13 months';
                alter table aud.change_log enable trigger user;
                """, Ct);
        }

        var archives = await ArchivesAsync(code);
        var run = await archives.RunAsync(BaselineSeed.SystemUserId, Ct);
        Assert.Contains(run.Messages, m => m.Contains("not verified", StringComparison.Ordinal) && m.Contains(AuditArchives.RowChanged, StringComparison.Ordinal));
        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.change_log where occurred_at < $1", Ct, FirstOfMonth(now).AddMonths(-12)));
        // The database refuses the drop of a month whose archive did not verify, whoever asks.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(rw, "select aud.drop_archived_partition('change_log', $1)", Ct, month));
        Assert.Equal("ck_archives_drop", refused.ConstraintName);

        // A changed file is found by a later verification.
        var empty = await AccessHarness.ScalarAsync<Guid>(rw, "select id from aud.archives where table_name = 'access_log' order by month limit 1", Ct);
        var key = await AccessHarness.ScalarAsync<string>(rw, "select storage_key from doc.files where owner_type = 'aud.archives' and owner_id = $1", Ct, empty);
        await File.WriteAllBytesAsync(Path.Combine(_files, key), [1, 2, 3], Ct);
        var check = await archives.VerifyAsync(empty, Ct);
        Assert.False(check.Ok);
        Assert.Contains(AuditArchives.FileChanged, check.Problems);
        var verification = await AccessHarness.ScalarAsync<string>(rw, "select verification::text from aud.archives where id = $1", Ct, empty);
        Assert.Contains("\"ok\": false", verification, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_AUD_05_floor_the_last_twelve_months_stay_live_and_months_go_oldest_first_whatever_the_application_asks()
    {
        var code = await _h.ProvisionAsync("af", Ct);
        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        var now = DateTimeOffset.UtcNow;
        var recent = DateOnly.FromDateTime(FirstOfMonth(now).AddMonths(-11).UtcDateTime);
        var floor = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(rw,
            "select aud.record_archive($1, 'change_log', $2, 0, null, null, $3, '\\x00'::bytea, now(), $4)", Ct, Guid.CreateVersion7(), recent, Guid.CreateVersion7(), BaselineSeed.SystemUserId));
        Assert.Equal("ck_archives_floor", floor.ConstraintName);

        // A month with an earlier month still live is refused (oldest first).
        var later = DateOnly.FromDateTime(FirstOfMonth(now).AddMonths(-14).UtcDateTime);
        var order = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(rw,
            "select aud.record_archive($1, 'change_log', $2, 0, null, null, $3, '\\x00'::bytea, now(), $4)", Ct, Guid.CreateVersion7(), later, Guid.CreateVersion7(), BaselineSeed.SystemUserId));
        Assert.Equal("ck_archives_order", order.ConstraintName);

        // The application login can neither drop an audit partition itself nor delete or change an archive row.
        var partition = "change_log_p" + FirstOfMonth(now).AddMonths(-20).ToString("yyyy_MM", System.Globalization.CultureInfo.InvariantCulture);
        await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(rw, $"drop table aud.{partition}", Ct));
        await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(rw, "delete from aud.archives", Ct));

        // The setting cannot go below 12 months, and changing it waits for a second person.
        await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        Assert.Equal(12, await AccessHarness.ScalarAsync<int>(owner, "select (validation ->> 'min')::int from cfg.settings where key = $1", Ct, KernelSettingKeys.AudRetentionLiveMonths));
        Assert.True(await AccessHarness.ScalarAsync<bool>(owner, "select requires_approval from cfg.settings where key = $1", Ct, KernelSettingKeys.AudRetentionLiveMonths));
    }

    [Fact]
    public async Task FR_KRN_AUD_05_the_archive_job_runs_in_the_worker_and_the_archives_are_listed_to_auditors_only()
    {
        await using var rig = await JobRig.StartAsync(fx, "aj", Ct);
        var now = DateTimeOffset.UtcNow;
        await RebuildChainAsync(rig.Code, [FirstOfMonth(now).AddMonths(-18).AddDays(4), now.AddMinutes(-1)]);
        var store = new LocalFolderFileStore(_files);
        var queued = await rig.QueueAsync(KernelJobs.AuditArchive, ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(extra: s => { s.RemoveAll<IFileStore>(); s.AddSingleton<IFileStore>(store); }), Ct);
        Assert.Equal("succeeded", await rig.StatusAsync(queued, Ct));
        Assert.True(await rig.ScalarAsync<long>("select count(*) from aud.archives where dropped_at is not null and table_name = 'change_log'", Ct) >= 1, await rig.DumpAsync(Ct));

        // The list needs aud.verify: a plain user is refused.
        var plain = await _h.UserAsync(Ct);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await _h.GetAsync(plain, "/api/aud/archives", Ct)).Status);
        var auditor = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await _h.GetAsync(auditor, "/api/aud/archives", Ct)).Status);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await _h.PostAsync(auditor, $"/api/aud/archives/{Guid.CreateVersion7()}/verify", null, Ct)).Status);
    }

    [Fact]
    public async Task FR_KRN_AUD_06_a_change_made_through_ai_is_marked_ai_with_the_confirming_person_and_the_chain_holds()
    {
        var code = await _h.ProvisionAsync("ai", Ct);
        var person = await _h.UserAsync(Ct, code);
        var accessor = new FixedAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", person.ToString())], "test")) } };
        var audit = new HttpAuditContext(accessor);
        Assert.NotEqual(AuditSources.Ai, audit.Source);

        var entity = Guid.CreateVersion7();
        await using (var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct))
        {
            using (AuditAmbient.BeginAiAssisted(audit))
            {
                Assert.Equal(AuditSources.Ai, audit.Source);
                Assert.Equal(AuditSources.Ai, AuditAmbient.Source);
                var now = DateTimeOffset.UtcNow;
                await AuditDb.AppendChangesAsync(rw, null, [new ChangeEntry(Guid.CreateVersion7(now), now, audit.ActorUserId, audit.ActorKind, "org.org_unit_types", entity, null, "update",
                    [new JsonObject { ["field"] = "code", ["after"] = "drafted-by-ai" }], null, audit.CorrelationId, null, audit.Source, person)], Ct);
            }

            // Outside the scope the source is the request's again.
            Assert.NotEqual(AuditSources.Ai, audit.Source);
            Assert.Equal("ai", await AccessHarness.ScalarAsync<string>(rw, "select source from aud.change_log where entity_id = $1", Ct, entity));
            Assert.Equal(person, await AccessHarness.ScalarAsync<Guid>(rw, "select actor_user_id from aud.change_log where entity_id = $1", Ct, entity));
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime);
            Assert.True((await ChainVerifier.VerifyAsync(rw, null, today.AddDays(-1), today.AddDays(1), markVerified: false, _h.Clock, Ct)).Intact);
        }

        // Another person's request never inherits the scope's mark, and a scope without a person is refused (no client can claim it).
        var other = new HttpAuditContext(new FixedAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.CreateVersion7().ToString())], "test")) } });
        using (AuditAmbient.BeginAiAssisted(audit))
        {
            Assert.NotEqual(AuditSources.Ai, other.Source);
        }

        Assert.Throws<InvalidOperationException>(() => AuditAmbient.BeginAiAssisted(new SystemAuditContext()));

        // Audit search finds the AI-assisted changes by their source.
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var search = await _h.GetAsync(admin, "/api/aud/changes?source=ai", Ct, code);
        Assert.Equal(System.Net.HttpStatusCode.OK, search.Status);
        Assert.Contains(entity.ToString(), search.Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ support

    private static DateTimeOffset FirstOfMonth(DateTimeOffset at) => new(at.Year, at.Month, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Empties the customer's log (the owner, triggers off) and writes a fresh chain through the real append function, one entry at each time given.</summary>
    private async Task RebuildChainAsync(string code, IReadOnlyList<DateTimeOffset> times)
    {
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                alter table aud.change_log disable trigger user;
                delete from aud.change_log;
                alter table aud.change_log enable trigger user;
                alter table aud.chain_anchors disable trigger user;
                delete from aud.chain_anchors;
                alter table aud.chain_anchors enable trigger user;
                """, Ct);
            // The customer keeps 12 months live (the floor), so the old months of this test are due.
            await AccessHarness.ExecAsync(owner, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), $1, 'tenant', null, '12'::jsonb, now(), $2, now(), $2)
                on conflict (setting_key, layer, scope_id) do update set value = excluded.value
                """, Ct, KernelSettingKeys.AudRetentionLiveMonths, BaselineSeed.SystemUserId);
        }

        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        foreach (var at in times)
        {
            await AuditDb.AppendChangesAsync(rw, null, [new ChangeEntry(Guid.CreateVersion7(at), at, null, "system", "org.companies", Guid.CreateVersion7(at), null, "update",
                [new JsonObject { ["field"] = "code", ["after"] = "x" }], null, null, null, "system", BaselineSeed.SystemUserId)], Ct);
        }
    }

    private async Task AccessRowAsync(string code, DateTimeOffset at)
    {
        await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into aud.access_log (id, occurred_at, actor_user_id, entity_type, entity_id, fields, action, row_count, created_at, created_by)
            values ($1, $2, $3, 'hrm.persons', $1, array['date_of_birth'], 'view', 1, $2, $3)
            """, Ct, Guid.CreateVersion7(at), at, BaselineSeed.SystemUserId);
    }

    private async Task<AuditArchives> ArchivesAsync(string code)
    {
        var dataSource = await _h.App.Services.GetRequiredService<Erp.Kernel.Application.ControlPlane.Tenancy.ITenantDataSourceFactory>().GetAsync(await fx.TenantAsync(code, Ct), Ct);
        return new AuditArchives(new FixedTenant(dataSource), new FixedContext(code), _h.Clock, new LocalFolderFileStore(_files), new FileEncryption(new FixedContext(code), fx.Secrets), fx.Options);
    }

    /// <summary>One request's context of its own (the framework's accessor shares one value per async flow).</summary>
    private sealed class FixedAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class FixedTenant(System.Data.Common.DbDataSource source) : ITenantConnectionProvider
    {
        public System.Data.Common.DbDataSource DataSource => source;
    }

    private sealed class FixedContext(string code) : ITenantContext
    {
        public bool IsResolved => true;

        public string TenantCode => code;

        public TenantAccessMode AccessMode => TenantAccessMode.Full;

        public IReadOnlySet<string> InstalledModules => new HashSet<string> { "kernel", "hrm" };

        public string EnvironmentType => "production";
    }
}
