using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.68a Build item 6 (FR-HRM-API-12, MOB-40 to -47, ATT-36, ATT-43, ATT-46, ATT-56, OFF-03, OFF-05, OFF-08, FR-XM-26; R-1019): the attendance functions of the app's
/// REAL client layer (<c>mobile/packages/api-client/src/attendance.ts</c> with the outbox and offline store of S1.65c) run under Node against a real API host of a customer set up
/// for phone punches (the S1.64b <c>LocationRig</c>: sites, fence, policy, notice, a phone session), on the harness's clock: the four modes' verdicts as the app shows them, an
/// offline punch of 08:58 received at 11:20 with both times, a replayed and a doubled punch kept once, a correction queued without a connection and synced, and a locked day
/// whose correction the server refuses. The app's location is a fixed point the test gives (the fake location provider of the phone).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AttendanceContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;
    private LocationRig? _rig;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mga");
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

        // The phone's host: the same customer database on a real loopback port, on the harness's clock (the phone's clock is set to it by the scenario).
        _real = await ContractHosts.SharedAsync(fx, nameof(AttendanceContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "attendance_mode_a_refuses_far_and_accepts_inside", "attendance_mode_b_keeps_a_far_punch_flagged_for_review", "attendance_mode_c_keeps_every_place",
        "attendance_mode_d_flags_a_punch_outside_sites_and_assignments", "attendance_offline_punch_keeps_both_times", "attendance_replayed_and_doubled_punch_is_kept_once",
        "attendance_correction_queued_offline_then_synced", "attendance_locked_day_refuses_a_correction", "attendance_correction_field_refusal_is_readable",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-40")]
    [Trait("Requirement", "FR-HRM-MOB-41")]
    [Trait("Requirement", "FR-HRM-MOB-42")]
    [Trait("Requirement", "FR-HRM-MOB-43")]
    [Trait("Requirement", "FR-HRM-MOB-45")]
    [Trait("Requirement", "FR-HRM-MOB-46")]
    [Trait("Requirement", "FR-HRM-ATT-43")]
    [Trait("Requirement", "FR-HRM-OFF-05")]
    public async Task FR_HRM_MOB_40_the_app_attendance_client_keeps_its_contract_with_the_server(string scenario)
    {
        var root = ContractNode.RepositoryRoot();
        await ContractNode.RunAsync(root, scenario, Path.Combine(root, "mobile", "packages", "api-client", "src"), new Uri(_real.Urls.Single()).Port, Phone, AnswerAsync, Ct);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Suite", "MobileAssurance")]
    [Trait("Requirement", "FR-HRM-ROA-02")]
    [Trait("Requirement", "FR-HRM-API-01")]
    public Task FR_HRM_ROA_02_the_frozen_calls_of_the_released_app_get_the_answers_they_got(string scenario) => ContractReplay.RunAsync(scenario, _real, Phone, AnswerAsync, Ct);

    private Dictionary<string, string> Phone => new() { ["CONTRACT_HOST"] = TenancyFixture.HostOf(_h.Code), ["CONTRACT_CODE"] = _h.Code };

    private async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        switch ((string?)ask["kind"])
        {
            case "attendance_setup":
            {
                var mode = (string?)ask["mode"] ?? "C";
                var acknowledged = (bool?)ask["acknowledged"] == true;
                if (TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).Day == 1)
                {
                    _h.Clock.Advance(TimeSpan.FromDays(1)); // the app asks for this month and the cases work on yesterday: on the first of a month that is another one (R-3220)
                }

                _rig = await LocationRig.CreateAsync(_h, LocationRig.Policy(mode, reason: false), notice: acknowledged);
                if (!acknowledged)
                {
                    await _rig.PublishNoticeAsync("Why we take your position"); // published, not accepted: the app shows it first
                }

                DateTimeOffset? capture = null;
                if ((string?)ask["at"] is { Length: > 0 } at)
                {
                    _rig.ClockTo(1, at); // the next day, so the notice accepted at set-up was in force at the capture
                    capture = LocationRig.At(_rig.FirstDay.AddDays(1), (string?)ask["capture"] ?? at);
                }

                var today = _rig.Org.Today;
                var far = LocationRig.North(400m);
                var inside = LocationRig.North(20m);
                return new JsonObject
                {
                    ["token"] = _rig.PhoneToken,
                    ["sessionId"] = _rig.Session.ToString(),
                    ["companyId"] = _rig.Org.Company.ToString(),
                    ["serverNow"] = _h.Clock.UtcNow.UtcDateTime.ToString("O"),
                    ["captureAt"] = capture?.UtcDateTime.ToString("O"),
                    ["today"] = ReportOrg.Iso(today),
                    ["yesterday"] = ReportOrg.Iso(today.AddDays(-1)),
                    ["inside"] = new JsonObject { ["latitude"] = inside.Lat, ["longitude"] = inside.Lon },
                    ["far"] = new JsonObject { ["latitude"] = far.Lat, ["longitude"] = far.Lon },
                };
            }

            case "lock_period":
            {
                // The attendance period row of a day is made when a rostered day is first worked out (S1.31): yesterday is rostered and processed, then every period of the
                // group is locked by SQL as a payroll lock leaves it.
                var yesterday = _rig!.Org.Today.AddDays(-1);
                await _rig.Org.RosterAsync(_rig.Employment, await _rig.Org.ShiftAsync("09:00", "17:00"), yesterday);
                await _rig.Org.ProcessAsync(_rig.Employment, yesterday, yesterday);
                await _h.ExecAsync("update hrm.attendance_periods set status = 'locked', locked_at = now(), lock_kind = 'manual', locked_by = created_by where pay_group_id = $1", Ct, _rig.Org.PayGroup);
                Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.attendance_periods where pay_group_id = $1 and status = 'locked'", Ct, _rig.Org.PayGroup) > 0);
                return new JsonObject { ["ok"] = true };
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
