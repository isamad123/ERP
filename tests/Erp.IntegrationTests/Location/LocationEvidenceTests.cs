#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// Part c of location attendance through the real API, access engine, receipt filter, job worker and PostgreSQL (slice S1.64c Build items 13 to 18; FR-HRM-ATT-67 to -82,
/// ROL-03, WSP-30, PRV-02, -06, -08, -10, -11, GHR-05, GHR-11, RPT-09, -10, FR-KRN-DOC-12; review S1.64b L1, L3, L5, L6): who sees the map and who sees a position (and only after
/// the acceptable-use acknowledgement, with a purpose when asked, written to the access log), never a trail, the evidence of one punch, the purge after the retention day
/// with legal hold, the person's own positions in the privacy copy and their erasure, the coarser kept copy of a policy, the switch judged as at capture, the simulator's
/// access-log line, the dashboard's location counts, the reports by site, the executive switch, the purpose register and the keyed receipt hash.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LocationEvidenceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = LocationRig.Root;
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "geo", services: LocationLogs.AddTo);
        await Licensed.WaitAsync(Ct);
        try
        {
            if (LicensedCodes.Add(_h.Code))
            {
                await LocationRig.LicenseAsync(fx, _h.Code);
            }
        }
        finally
        {
            Licensed.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<long> CountAsync(string sql, params object[] values) => _h.ScalarAsync<long>(sql, Ct, values);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Num(decimal d) => d.ToString(CultureInfo.InvariantCulture);

    private async Task<Guid> AcknowledgedHrAsync()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var ack = await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct);
        Assert.True(ack.Status == HttpStatusCode.Created, ack.Body);
        return hr;
    }

    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-HRM-WSP-30")]
    [Trait("Requirement", "FR-HRM-PRV-11")]
    [Fact]
    public async Task FR_HRM_ATT_72_ROL_03_S164c_a_map_viewer_sees_verdicts_by_site_and_only_an_evidence_reader_sees_positions_after_the_acceptable_use_with_a_logged_purpose()
    {
        var r = await LocationRig.CreateAsync(_h);
        var inside = LocationRig.North(20m);
        var far = LocationRig.North(400m);
        Assert.True((await r.PunchAsync("in", inside)).Status == HttpStatusCode.Created);
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        var flagged = await r.PunchAsync("out", far, reason: "Client visit");
        Assert.True(flagged.Status == HttpStatusCode.Created, flagged.Body);
        Assert.True(LocationRig.Punch(flagged).GetProperty("flagged").GetBoolean());
        var today = Iso(r.FirstDay);
        var map = $"{Root}/location-map?companyId={r.Org.Company}&date={today}";

        // The line manager (baseline, direct team) sees the two punches placed at the site with the verdict and the exception state; no position, cell or distance.
        var team = await _h.GetAsync(r.ManagerUser, map, Ct);
        Assert.True(team.Status == HttpStatusCode.OK, team.Body);
        Assert.Equal("site", team.Text("precision"));
        Assert.False(team.Json.GetProperty("evidence").GetBoolean());
        var points = team.Json.GetProperty("points").EnumerateArray().ToList();
        Assert.Equal(2, points.Count);
        Assert.All(points, p =>
        {
            Assert.Equal(JsonValueKind.Null, p.GetProperty("latitude").ValueKind);
            Assert.Equal(JsonValueKind.Null, p.GetProperty("cell").ValueKind);
            Assert.Equal(JsonValueKind.Null, p.GetProperty("distanceM").ValueKind);
        });
        Assert.Contains(points, p => p.GetProperty("result").GetString() == "outside" && p.GetProperty("exception").GetProperty("status").GetString() == "open");
        Assert.DoesNotContain(Num(far.Lat), team.Body, StringComparison.Ordinal);
        var site = team.Json.GetProperty("sites").EnumerateArray().Single();
        Assert.Equal(r.Site, site.GetProperty("siteId").GetGuid());
        Assert.Equal(Num(Math.Round(LocationRig.Centre.Lat, 4)), Num(site.GetProperty("centre").GetProperty("latitude").GetDecimal())); // the site's marker, a workplace
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ManagerUser, map + "&precision=grid", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ManagerUser, map + "&precision=exact", Ct)).Status);

        // The manager above is not the direct manager: nobody of the team is on their map.
        var boss = await _h.GetAsync(r.BossUser, map, Ct);
        Assert.True(boss.Status == HttpStatusCode.OK, boss.Body);
        Assert.Empty(boss.Json.GetProperty("points").EnumerateArray());

        // HR Admin holds the evidence permission: first the acceptable-use acknowledgement (once), then positions gridded by default and exact when asked.
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var refused = await _h.GetAsync(hr, map, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.location.use_not_acknowledged", refused.Body, StringComparison.Ordinal);
        Assert.False((await _h.GetAsync(hr, Root + "/location-use", Ct)).Json.GetProperty("acknowledged").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.location_use_acknowledgements where user_id = $1", hr));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 2, language = "en" }, Ct)).Status);

        var gridded = await _h.GetAsync(hr, map, Ct);
        Assert.True(gridded.Status == HttpStatusCode.OK, gridded.Body);
        Assert.Equal("grid", gridded.Text("precision"));
        var cell = gridded.Json.GetProperty("points").EnumerateArray().First(p => p.GetProperty("result").GetString() == "inside");
        Assert.Equal(Num(Math.Round(inside.Lat, 3)) + "," + Num(Math.Round(inside.Lon, 3)), cell.GetProperty("cell").GetString());
        Assert.DoesNotContain(Num(inside.Lat), gridded.Body, StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence' and fields = '{grid_cell}' and row_count = 2 and view_scope like $2", hr, $"company={r.Org.Company:D};%;precision=grid"));

        var exact = await _h.GetAsync(hr, map + "&precision=exact", Ct);
        Assert.True(exact.Status == HttpStatusCode.OK, exact.Body);
        var precise = exact.Json.GetProperty("points").EnumerateArray().First(p => p.GetProperty("result").GetString() == "outside");
        Assert.Equal(far.Lat, precise.GetProperty("latitude").GetDecimal());
        Assert.Equal(far.Lon, precise.GetProperty("longitude").GetDecimal());
        Assert.InRange(precise.GetProperty("distanceM").GetDecimal(), 299m, 301m);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and fields = '{position}' and action = 'view' and row_count = 2 and purpose is null", hr));

        // With the company asking why, a position needs a purpose; the purpose is kept with the view.
        await r.SettingAsync("hrm.att.evidence_purpose_required", true);
        var noPurpose = await _h.GetAsync(hr, map + "&precision=exact", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noPurpose.Status);
        Assert.Contains("errors.hrm.location.purpose_required", noPurpose.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(hr, map + "&precision=site", Ct)).Status); // no position, no purpose needed
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(hr, map + "&precision=exact&purpose=" + Uri.EscapeDataString("Review of the outside punch"), Ct)).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and purpose = 'Review of the outside punch'", hr));

        // No position or grid cell reached a log line (PRV-02).
        Assert.DoesNotContain(LocationLogs.Instance.Lines, l => l.Contains(Num(far.Lat), StringComparison.Ordinal) || l.Contains(Num(inside.Lat), StringComparison.Ordinal));
    }

    [Trait("Requirement", "FR-HRM-ATT-74")]
    [Trait("Requirement", "FR-HRM-ATT-69")]
    [Fact]
    public async Task FR_HRM_ATT_74_S164c_a_range_answers_one_point_per_person_day_and_site_never_a_trail_and_ranges_are_capped()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C"));
        foreach (var (direction, metres) in new[] { ("in", 10m), ("out", 30m), ("in", 50m) })
        {
            var punched = await r.PunchAsync(direction, LocationRig.North(metres));
            Assert.True(punched.Status == HttpStatusCode.Created, punched.Body);
            _h.Clock.Advance(TimeSpan.FromMinutes(30)); // outside the duplicate window
        }

        var hr = await AcknowledgedHrAsync();
        var day = await _h.GetAsync(hr, $"{Root}/location-map?companyId={r.Org.Company}&date={Iso(r.FirstDay)}&employmentId={r.Employment}&precision=exact", Ct);
        Assert.True(day.Status == HttpStatusCode.OK, day.Body);
        Assert.True(day.Json.GetProperty("oneDay").GetBoolean());
        Assert.Equal(3, day.Json.GetProperty("points").GetArrayLength());

        var range = await _h.GetAsync(hr, $"{Root}/location-map?companyId={r.Org.Company}&from={Iso(r.FirstDay.AddDays(-6))}&to={Iso(r.FirstDay)}&employmentId={r.Employment}&precision=exact", Ct);
        Assert.True(range.Status == HttpStatusCode.OK, range.Body);
        Assert.False(range.Json.GetProperty("oneDay").GetBoolean());
        var only = range.Json.GetProperty("points").EnumerateArray().Single(); // the first punch of the day at the site, never the sequence
        Assert.Equal(LocationRig.North(10m).Lat, only.GetProperty("latitude").GetDecimal());

        var tooLong = await _h.GetAsync(hr, $"{Root}/location-map?companyId={r.Org.Company}&from={Iso(r.FirstDay.AddDays(-31))}&to={Iso(r.FirstDay)}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.Status);
        Assert.Contains("errors.hrm.location.map.range_too_long", tooLong.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(hr, $"{Root}/location-map?companyId={r.Org.Company}&precision=everything", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-ATT-73")]
    [Fact]
    public async Task FR_HRM_ATT_73_S164c_the_evidence_of_one_punch_needs_the_evidence_permission_and_each_view_is_access_logged_with_the_punch()
    {
        var r = await LocationRig.CreateAsync(_h);
        var far = LocationRig.North(600m);
        var punch = await r.PunchAsync("in", far, reason: "Site visit");
        var eventId = LocationRig.EventOf(punch);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ManagerUser, $"{Root}/location-evidence/{eventId}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.User, $"{Root}/location-evidence/{eventId}", Ct)).Status);

        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.Conflict, (await _h.GetAsync(hr, $"{Root}/location-evidence/{eventId}", Ct)).Status); // acceptable use first
        await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "ur" }, Ct);
        var detail = await _h.GetAsync(hr, $"{Root}/location-evidence/{eventId}", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        Assert.Equal(far.Lat, detail.Json.GetProperty("position").GetProperty("latitude").GetDecimal());
        Assert.Equal("Site visit", detail.Text("reason"));
        Assert.Equal("B", detail.Text("mode"));
        Assert.Equal("open", detail.Json.GetProperty("exception").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(hr, $"{Root}/location-evidence/{Guid.CreateVersion7()}", Ct)).Status);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and 'position' = any(fields) and 'reason' = any(fields)", hr, eventId));
    }

    [Trait("Requirement", "FR-HRM-ATT-77")]
    [Trait("Requirement", "FR-KRN-DOC-12")]
    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Fact]
    public async Task FR_HRM_ATT_77_DOC_12_S164c_the_purge_clears_positions_after_their_retention_day_keeps_the_verdict_and_respects_legal_hold()
    {
        var r = await LocationRig.CreateAsync(_h, retentionMonths: 1);
        var punch = await r.PunchAsync("in", LocationRig.North(20m));
        var eventId = LocationRig.EventOf(punch);
        var until = await _h.ScalarAsync<DateTime>("select retention_until::timestamp from hrm.location_evidence where event_id = $1", Ct, eventId);
        Assert.Equal(r.FirstDay.AddMonths(1), DateOnly.FromDateTime(until));

        // The database lets a row change only by the purge of its position, never before the retention day, and never anything else.
        var early = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(
            "update hrm.location_evidence set position = null, grid_cell = null, purged_at = now(), purge_reason = 'retention' where event_id = $1", Ct, eventId));
        Assert.Equal("ck_location_evidence_purge", early.ConstraintName);
        var other = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.location_evidence set result = 'outside' where event_id = $1", Ct, eventId));
        Assert.Equal("ER001", other.SqlState);
        await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.location_evidence where event_id = $1", Ct, eventId));

        // Past the retention day, a person whose records are on legal hold keeps the position.
        _h.Clock.Advance(TimeSpan.FromDays(40));
        var hold = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason,
                                   key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.employments', $3, 'TEST dispute.pdf', 'application/pdf', 10, 'x', 'tenants/x/files/held', 1, true, 'clean', true, 'TEST dispute', 1, now(), $4, now(), $4, 1)
            """, Ct, hold, r.Org.Company, r.Employment, BaselineSeed.SystemUserId);
        var held = await RunPurgeAsync();
        Assert.Contains(held, l => l.Contains("0 position(s) cleared", StringComparison.Ordinal) && l.Contains("1 kept on legal hold", StringComparison.Ordinal));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.location_evidence where event_id = $1 and position is not null and purged_at is null", eventId));

        // Released, the next run clears the position and the grid cell; the verdict, distance and times stay; the person's own page shows no position any more.
        await _h.ExecAsync("update doc.files set legal_hold = false where id = $1", Ct, hold);
        var before = await _h.ScalarAsync<string>("select result || '|' || coalesce(distance_m::text, '') || '|' || captured_at::text || '|' || site_id::text from hrm.location_evidence where event_id = $1", Ct, eventId);
        var cleared = await RunPurgeAsync();
        Assert.Contains(cleared, l => l.Contains("1 position(s) cleared", StringComparison.Ordinal));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.location_evidence where event_id = $1 and position is null and grid_cell is null and purge_reason = 'retention' and purged_at is not null", eventId));
        Assert.Equal(before, await _h.ScalarAsync<string>("select result || '|' || coalesce(distance_m::text, '') || '|' || captured_at::text || '|' || site_id::text from hrm.location_evidence where event_id = $1", Ct, eventId));
        Assert.Equal("inside", await _h.ScalarAsync<string>("select location_result from hrm.attendance_events where id = $1", Ct, eventId));
        Assert.Contains("1 position(s) cleared", string.Join("|", cleared), StringComparison.Ordinal);
        var twice = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(
            "update hrm.location_evidence set purged_at = now(), purge_reason = 'erasure' where event_id = $1", Ct, eventId));
        Assert.Equal("ck_location_evidence_purge", twice.ConstraintName); // once only
    }

    private async Task<IReadOnlyList<string>> RunPurgeAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var run = await jobs.QueueAsync("hrm.location_evidence_purge", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct); // the legal-hold check reads the harness's file store
        var logs = await jobs.LogsAsync(run, Ct);
        Assert.True(await jobs.StatusAsync(run, Ct) == "succeeded", string.Join(" | ", logs));
        return logs;
    }

    [Trait("Requirement", "FR-HRM-PRV-10")]
    [Trait("Requirement", "FR-HRM-GHR-05")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Fact]
    public async Task GHR_05_PRV_10_S164c_the_person_s_copy_holds_their_own_positions_and_an_erasure_clears_them_and_nothing_else()
    {
        var r = await LocationRig.CreateAsync(_h);
        var at = LocationRig.North(15m);
        var eventId = LocationRig.EventOf(await r.PunchAsync("in", at));
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Employment);
        var subject = new PersonalDataSubject(person, [r.Employment], [r.User], r.Org.Hr);

        // Review S1.64b L3: the copy holds the person's own position, decrypted; no other restricted column of theirs is shown.
        var section = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm").ExportAsync(subject, Ct), fx);
        var evidence = section.Tables.Single(t => t.Table == "hrm.location_evidence");
        Assert.Equal("location", evidence.Category);
        Assert.False(evidence.Withheld.ContainsKey("position"));
        var position = evidence.Rows.Single()["position"]!.GetValue<string>();
        Assert.Contains(Num(at.Lat), position, StringComparison.Ordinal);

        // The erasure of the category clears the kept position and cell, and only that: the verdict and the punch stay (FR-XM-05).
        var erased = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm").EraseAsync(subject, ["location"], "TEST erasure", Ct), fx);
        Assert.Equal(1, erased.Single(e => e.Category == "location").Anonymised);
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.location_evidence where event_id = $1 and position is null and grid_cell is null and purge_reason = 'erasure' and result = 'inside'", eventId));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.attendance_events where id = $1", eventId));
        var holdings = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IEnumerable<IPersonalDataSource>>().Single(s => s.ModuleCode == "hrm").HoldingsAsync(subject, Ct), fx);
        Assert.DoesNotContain(holdings, h => h.Category == "location");
    }

    [Trait("Requirement", "FR-HRM-ATT-80")]
    [Trait("Requirement", "FR-HRM-ATT-82")]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [Fact]
    public async Task FR_HRM_ATT_80_82_S164c_a_policy_keeps_a_coarser_copy_and_a_punch_captured_before_the_switch_changed_records_time_only()
    {
        var policy = JsonSerializer.SerializeToNode(LocationRig.Policy())!.AsObject();
        policy["positionDecimals"] = 3;
        var r = await LocationRig.CreateAsync(_h, policy);
        var at = LocationRig.North(20m);
        var kept = await r.PunchAsync("in", at);
        Assert.True(kept.Status == HttpStatusCode.Created, kept.Body);
        Assert.Equal("inside", LocationRig.Punch(kept).GetProperty("result").GetString()); // judged on the exact position
        var mine = await _h.GetAsync(r.User, Root + "/my-locations", Ct);
        Assert.Equal(Math.Round(at.Lat, 3), mine.Json.GetProperty("items")[0].GetProperty("position").GetProperty("latitude").GetDecimal()); // the kept copy is coarser

        // Review S1.64b L5: a punch captured offline before the switch last changed (the phone, told location was off, sent no position) records time and device only.
        var before = _h.Clock.UtcNow.AddMinutes(-30);
        var earlier = await r.PunchAsync("out", null, capturedAt: before, status: "unavailable", offline: true);
        Assert.True(earlier.Status == HttpStatusCode.Created, earlier.Body);
        Assert.False(LocationRig.Punch(earlier).GetProperty("locationChecked").GetBoolean());
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where event_id = $1", LocationRig.EventOf(earlier)));

        // Captured after the change and sent later, it is judged as usual.
        _h.Clock.Advance(TimeSpan.FromHours(2));
        var later = await r.PunchAsync("in", null, capturedAt: _h.Clock.UtcNow.AddMinutes(-40), status: "unavailable", offline: true, reason: "No signal");
        Assert.True(LocationRig.Punch(later).GetProperty("locationChecked").GetBoolean(), later.Body);
    }

    /// <summary>
    /// Review S1.64c M1 (R-989): the switch is judged by its value at the capture, and only for a punch held without a position. A later save of the switch that leaves it
    /// on (a re-save, a value at another layer) never lets a punch sent later skip the check: with a strict policy that forbids offline punches, a far punch backdated before
    /// the save is still refused, with or without a position. A punch held without a position while the switch was off records time and device only.
    /// </summary>
    [Trait("Requirement", "FR-HRM-ATT-36")]
    [Trait("Requirement", "FR-HRM-ATT-82")]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [Fact]
    public async Task FR_HRM_ATT_36_82_S164c_review_M1_the_switch_is_judged_by_its_value_at_the_capture_and_only_for_a_punch_without_a_position()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false, offline: false));
        var far = LocationRig.North(3000m);
        Assert.Equal(HttpStatusCode.BadRequest, (await r.PunchAsync("in", far)).Status); // control: refused when sent at once

        // The switch is saved again, on as before; punches captured an hour earlier and sent now are judged as usual and refused.
        _h.Clock.Advance(TimeSpan.FromHours(2));
        await r.SettingAsync("hrm.att.location_enabled", true);
        var withPosition = await r.PunchAsync("in", far, capturedAt: _h.Clock.UtcNow.AddHours(-1), offline: true);
        Assert.Contains("errors.hrm.location.offline_not_allowed", withPosition.Body, StringComparison.Ordinal);
        var withoutPosition = await r.PunchAsync("in", null, capturedAt: _h.Clock.UtcNow.AddHours(-1), status: "unavailable", offline: true);
        Assert.Contains("errors.hrm.location.offline_not_allowed", withoutPosition.Body, StringComparison.Ordinal);

        // Off for an hour, then on again: a punch held without a position during that hour records time and device only; one with a position is still judged.
        _h.Clock.Advance(TimeSpan.FromHours(1));
        await r.SettingAsync("hrm.att.location_enabled", false);
        _h.Clock.Advance(TimeSpan.FromHours(1));
        await r.SettingAsync("hrm.att.location_enabled", true);
        var heldWhileOff = await r.PunchAsync("out", null, capturedAt: _h.Clock.UtcNow.AddMinutes(-30), status: "unavailable", offline: true);
        Assert.True(heldWhileOff.Status == HttpStatusCode.Created, heldWhileOff.Body);
        Assert.False(LocationRig.Punch(heldWhileOff).GetProperty("locationChecked").GetBoolean());
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.location_evidence where event_id = $1", LocationRig.EventOf(heldWhileOff)));
        var farWhileOff = await r.PunchAsync("out", far, capturedAt: _h.Clock.UtcNow.AddMinutes(-20), offline: true);
        Assert.Contains("errors.hrm.location.offline_not_allowed", farWhileOff.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ATT-42")]
    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Fact]
    public async Task FR_HRM_ATT_42_S164c_review_L6_a_simulation_that_opens_stored_positions_writes_one_access_log_line()
    {
        var r = await LocationRig.CreateAsync(_h);
        await r.PunchAsync("in", LocationRig.North(20m));
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        await r.PunchAsync("out", LocationRig.North(500m), reason: "Visit");
        var sim = await _h.PostAsync(r.Org.Hr, Root + "/location-policy/simulate", new { companyId = r.Org.Company, days = 7, parameters = LocationRig.Policy("A", reason: false) }, Ct);
        Assert.True(sim.Status == HttpStatusCode.OK, sim.Body);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and purpose = 'policy_simulation' and row_count = 2 and fields = '{position}'", r.Org.Hr));
    }

    [Trait("Requirement", "FR-HRM-ATT-68")]
    [Trait("Requirement", "FR-HRM-ATT-75")]
    [Trait("Requirement", "FR-HRM-RPT-09")]
    [Trait("Requirement", "FR-HRM-RPT-10")]
    [Fact]
    public async Task FR_HRM_ATT_68_RPT_09_10_S164c_the_dashboard_counts_remote_and_sent_later_people_reports_count_by_site_and_the_executive_view_waits_for_its_switch()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C"));
        Assert.True((await r.PunchAsync("in", LocationRig.North(20m))).Status == HttpStatusCode.Created);
        _h.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.True((await r.PunchAsync("out", LocationRig.North(900m), capturedAt: _h.Clock.UtcNow.AddMinutes(-15), offline: true)).Status == HttpStatusCode.Created);

        var dashboard = await _h.GetAsync(r.Org.Hr, $"/api/hrm/attendance/dashboard?companyId={r.Org.Company}", Ct);
        Assert.True(dashboard.Status == HttpStatusCode.OK, dashboard.Body);
        var totals = dashboard.Json.GetProperty("totals");
        Assert.Equal(1, totals.GetProperty("remote").GetInt32());
        Assert.Equal(1, totals.GetProperty("syncedLater").GetInt32());
        Assert.Equal(0, totals.GetProperty("fieldDuty").GetInt32());
        foreach (var flag in new[] { "remote", "synced_later" })
        {
            var list = await _h.GetAsync(r.Org.Hr, $"/api/hrm/attendance/dashboard/location-people?companyId={r.Org.Company}&flag={flag}", Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            Assert.Equal(r.Employment, list.Json.GetProperty("items").EnumerateArray().Single().GetProperty("employmentId").GetGuid()); // the count equals its list
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(r.Org.Hr, $"/api/hrm/attendance/dashboard/location-people?companyId={r.Org.Company}&flag=anywhere", Ct)).Status);

        var sites = await _h.GetAsync(r.Org.Hr, $"/api/hrm/attendance/reports/location_sites?companyId={r.Org.Company}", Ct);
        Assert.True(sites.Status == HttpStatusCode.OK, sites.Body);
        var row = sites.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("siteId").ValueKind == JsonValueKind.String && i.GetProperty("siteId").GetGuid() == r.Site);
        Assert.Equal(2, row.GetProperty("punches").GetInt64());
        Assert.Equal(1, row.GetProperty("inside").GetInt64());
        Assert.Equal(1, row.GetProperty("sentLater").GetInt64());
        Assert.DoesNotContain("position", sites.Body, StringComparison.OrdinalIgnoreCase);
        var weeks = await _h.GetAsync(r.Org.Hr, $"/api/hrm/attendance/reports/location_weeks?companyId={r.Org.Company}", Ct);
        Assert.True(weeks.Status == HttpStatusCode.OK, weeks.Body);
        Assert.Equal(2, weeks.Json.GetProperty("summary").GetProperty("punches").GetInt64());
        var team = await _h.GetAsync(r.ManagerUser, $"/api/hrm/attendance/reports/location_sites?companyId={r.Org.Company}", Ct);
        Assert.True(team.Status is HttpStatusCode.OK or HttpStatusCode.Forbidden, team.Body);
        if (team.Status == HttpStatusCode.OK)
        {
            Assert.Empty(team.Json.GetProperty("items").EnumerateArray()); // a count of everyone is never cut to a team: the team scope sees none
        }

        // The company-wide summary: its own permission (the HR test user holds every HR permission), off until the company switches it on (MD-17).
        var off = await _h.GetAsync(r.Org.Hr, $"{Root}/location-map/summary?companyId={r.Org.Company}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, off.Status);
        Assert.Contains("errors.hrm.location.executive_off", off.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "hr_admin"), $"{Root}/location-map/summary?companyId={r.Org.Company}", Ct)).Status); // no baseline role
        await r.SettingAsync("hrm.att.map_executive_enabled", true);
        var on = await _h.GetAsync(r.Org.Hr, $"{Root}/location-map/summary?companyId={r.Org.Company}", Ct);
        Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        // Two punches of one person: under the company's smallest group the place is named and shows no count, from whichever page it is asked (G35, R-3949; the counts of a larger group: ReportGapTests).
        var place = on.Json.GetProperty("bySite").EnumerateArray().Single(s => s.GetProperty("siteId").ValueKind == JsonValueKind.String);
        Assert.True(place.GetProperty("suppressed").GetBoolean() && !place.TryGetProperty("punches", out _), on.Body);
        Assert.DoesNotContain(r.Employment.ToString(), on.Body, StringComparison.Ordinal); // counts only, no person
    }

    [Trait("Requirement", "FR-HRM-PRV-08")]
    [Trait("Requirement", "FR-HRM-PRV-09")]
    [Trait("Requirement", "FR-HRM-GHR-11")]
    [Fact]
    public async Task PRV_08_GHR_11_S164c_the_purpose_register_starts_as_drafts_without_a_legal_basis_and_a_row_is_reviewed_only_with_one()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var first = await _h.PostAsync(hr, Root + "/location-purposes/suggested", null, Ct);
        Assert.True(first.Status is HttpStatusCode.Created or HttpStatusCode.OK, first.Body);
        var again = await _h.PostAsync(hr, Root + "/location-purposes/suggested", null, Ct);
        Assert.Equal(0, again.Json.GetProperty("added").GetInt32()); // by code, once
        var register = await _h.GetAsync(hr, Root + "/location-purposes/register", Ct);
        Assert.True(register.Status == HttpStatusCode.OK, register.Body);
        Assert.Equal(0, register.Json.GetProperty("missingSuggestions").GetInt32());
        var row = register.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "device_facts");
        Assert.Equal("to_review", row.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("legalBasis").ValueKind); // never shipped filled in
        Assert.Equal(JsonValueKind.Null, row.GetProperty("retentionMonths").ValueKind);
        var id = row.GetProperty("id").GetGuid();

        var noBasis = await _h.PutAsync(hr, $"{Root}/location-purposes/{id}", new { status = "reviewed", rowVersion = row.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noBasis.Status);
        Assert.Contains("legalBasis", noBasis.Body, StringComparison.Ordinal);
        var reviewed = await _h.PutAsync(hr, $"{Root}/location-purposes/{id}", new
        {
            status = "reviewed", legalBasis = "TEST basis written by counsel", retentionMonths = 6, accessRoles = new[] { "hr_admin" }, rowVersion = row.GetProperty("rowVersion").GetInt64(),
        }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.OK, reviewed.Body);
        Assert.Equal(hr, reviewed.Json.GetProperty("reviewedBy").GetGuid());

        // Review S1.64c L3: a change to a reviewed row's words sends it back to review unless the same request marks it reviewed, which stamps the new reviewer.
        var other = await _h.UserAsync(Ct, null, "hr_admin");
        var changed = await _h.PutAsync(other, $"{Root}/location-purposes/{id}", new
        {
            legalBasis = "TEST basis written by counsel", retentionMonths = 3, accessRoles = new[] { "hr_admin" }, rowVersion = reviewed.Json.GetProperty("rowVersion").GetInt64(),
        }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal("to_review", changed.Json.GetProperty("status").GetString());
        var again2 = await _h.PutAsync(other, $"{Root}/location-purposes/{id}", new
        {
            status = "reviewed", legalBasis = "TEST basis written by counsel, second reading", retentionMonths = 3, accessRoles = new[] { "hr_admin" },
            rowVersion = changed.Json.GetProperty("rowVersion").GetInt64(),
        }, Ct);
        Assert.True(again2.Status == HttpStatusCode.OK, again2.Body);
        Assert.Equal(other, again2.Json.GetProperty("reviewedBy").GetGuid());
        var plain = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, Root + "/location-purposes/register", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, Root + "/location-purposes/suggested", null, Ct)).Status);
    }

    /// <summary>
    /// Review S1.64c L2: the map's points through the real export engine and job worker. Before the acceptable use the export ends failed with the gate's reason (never an
    /// empty file); after it, an exact export carries the position, asks for a reason (restricted class) and writes the location access-log row with its scope.
    /// </summary>
    [Trait("Requirement", "FR-HRM-ATT-70")]
    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-PRV-11")]
    [Fact]
    public async Task FR_HRM_ATT_70_S164c_review_L2_the_points_export_ends_with_the_gate_reason_and_an_exact_file_is_logged_with_its_scope()
    {
        var r = await LocationRig.CreateAsync(_h);
        var at = LocationRig.North(20m);
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", at)).Status);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.AssignAsync(hr, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var columns = new[] { "employeeNo", "workDate", "result", "latitude", "longitude" }.Select(c => new { field = c, label = c }).ToArray();
        var query = new { companyId = r.Org.Company, date = Iso(r.FirstDay), precision = "exact" };

        async Task<(Guid Id, JsonElement View)> RunAsync()
        {
            var asked = await _h.PostAsync(hr, "/api/itg/exports", new { source = "hrm.location_points", query, format = "csv", companyId = r.Org.Company, language = "en", columns, reason = "TEST complaint review" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var id = asked.Json.GetProperty("id").GetGuid();
            await using (var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
            {
                await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
            }

            return (id, (await _h.GetAsync(hr, $"/api/itg/exports/{id}", Ct)).Json.Clone());
        }

        var (_, refused) = await RunAsync();
        Assert.Equal("failed", refused.GetProperty("status").GetString());
        Assert.Contains("errors.hrm.location.use_not_acknowledged", refused.GetRawText(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        var (id, done) = await RunAsync();
        Assert.True(done.GetProperty("status").GetString() == "done", done.GetRawText());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(hr));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var csv = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Contains(Num(at.Lat), csv, StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync("select count(*) from aud.access_log where actor_user_id = $1 and action = 'export' and view_scope is not null and fields @> '{position}'", hr));
    }

    [Trait("Requirement", "FR-KRN-IAM-19")]
    [Trait("Requirement", "FR-HRM-PRV-02")]
    [Fact]
    public async Task PRV_02_S164c_review_L1_the_receipt_keeps_a_keyed_hash_of_the_request_and_still_answers_a_retry_of_a_receipt_written_before()
    {
        var r = await LocationRig.CreateAsync(_h);
        var key = LocationRig.Key();
        var at = LocationRig.North(20m);
        var first = await r.PunchAsync("in", at, key: key);
        Assert.True(first.Status == HttpStatusCode.Created, first.Body);
        var stored = await _h.ScalarAsync<string>("select request_hash from itg.client_actions where device_id = $1 and idempotency_key = $2", Ct, r.Device, key);
        Assert.StartsWith("k1:", stored, StringComparison.Ordinal);
        var retry = await r.PunchAsync("in", at, key: key);
        Assert.Equal(first.Status, retry.Status); // the same request is recognised by its keyed hash
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await r.PunchAsync("in", LocationRig.North(30m), key: key)).Status); // another body under the key

        // A receipt written before this rule keeps its unkeyed SHA-256: a retry of exactly that request is still answered from it.
        var legacyKey = LocationRig.Key();
        var body = JsonSerializer.Serialize(new
        {
            companyId = r.Org.Company, direction = "out", locationStatus = "ok", latitude = at.Lat, longitude = at.Lon, accuracyM = (decimal?)10m, mockLocation = false, offline = false,
            reason = (string?)null,
        });
        var legacy = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("POST\n" + Root + "/mobile-punches\n" + body)));
        await _h.ExecAsync("""
            insert into itg.client_actions (id, device_id, user_id, idempotency_key, request_hash, command, captured_at, device_time, received_at, clock_skew_seconds, outcome,
                response_status, result_ref, error_code, conflict_rule, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'hrm.attendance.mobile_punch', now(), now(), now(), 0, 'accepted', 201, null, null, null, now(), $3, now(), $3, 1)
            """, Ct, Guid.CreateVersion7(), r.Device, r.User, legacyKey, legacy);
        var answered = await r.PunchAsync("out", at, key: legacyKey);
        Assert.True(answered.Status == HttpStatusCode.Created, answered.Body);
        Assert.Equal(0L, await CountAsync("select count(*) from hrm.attendance_events where employment_id = $1 and direction = 'out'", r.Employment)); // answered from the receipt, not run again
    }
}
