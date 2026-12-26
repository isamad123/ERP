using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Trails;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.81e Build item 4 (CR-199 Part B2, R-2262, R-2264, R-2269, R-2270; FR-HRM-API-12, ATT-43, -72, -79, OFF-03, PRV-06): the work-time trail functions of the app's REAL client layer run
/// under Node against a real API host: the notice and the answer, a session for the phone that checked in, batches with gaps, a repeated one, one queued on a phone with a wrong clock, and every
/// refusal after which the phone deletes what it holds.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TrailContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;
    private WebApplication _real = null!;
    private TrailRig? _rig;
    private string? _claims;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await TrailRig.HarnessAsync(fx);
        _real = await ContractHosts.SharedAsync(fx, nameof(TrailContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
            Documents.DocumentTestServices.Register(services, _h.FilesRoot); // the person's day needs the file store, as the exit pages do
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "trail_notice_is_answered_then_a_check_in_opens_a_session_for_this_phone_only",
        "trail_points_and_gaps_reach_the_server_once_and_leave_the_phone",
        "trail_batch_queued_offline_by_a_phone_with_a_wrong_clock_is_judged_by_the_real_times",
        "trail_late_check_out_is_refused_and_a_hidden_session_comes_back",
        "trail_taken_back_or_switched_off_refuses_what_the_phone_still_holds",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-ATT-43")]
    [Trait("Requirement", "FR-HRM-ATT-79")]
    [Trait("Requirement", "FR-HRM-OFF-03")]
    [Trait("Requirement", "FR-HRM-PRV-06")]
    public async Task CR_199_FR_HRM_API_12_the_app_trail_client_keeps_its_contract_with_the_server(string scenario)
    {
        var root = ContractNode.RepositoryRoot();
        var phone = new Dictionary<string, string> { ["CONTRACT_HOST"] = TenancyFixture.HostOf(_h.Code), ["CONTRACT_CODE"] = _h.Code };
        await ContractNode.RunAsync(root, scenario, Path.Combine(root, "mobile", "packages", "api-client", "src"), new Uri(_real.Urls.Single()).Port, phone, AnswerAsync, Ct);
    }

    private JsonObject Now() => new() { ["serverNow"] = _h.Clock.UtcNow.UtcDateTime.ToString("O") };

    private async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        switch ((string?)ask["kind"])
        {
            case "trail_setup":
            {
                _rig = await TrailRig.CreateAsync(_h, accept: (bool?)ask["accept"] == true);
                var inside = LocationRig.North(20m);
                var other = await _rig.Location.AnotherPhoneAsync();
                var answer = Now();
                answer["token"] = _rig.Location.PhoneToken;
                answer["sessionId"] = _rig.Location.Session.ToString();
                answer["otherToken"] = other.Token;
                answer["otherSessionId"] = other.Session.ToString();
                answer["companyId"] = _rig.Org.Company.ToString();
                answer["day"] = TrailRig.Iso(_rig.Day);
                answer["inside"] = new JsonObject { ["latitude"] = inside.Lat, ["longitude"] = inside.Lon };
                return answer;
            }

            case "trail_clock":
                _rig!.ClockTo((string)ask["at"]!);
                return Now();
            case "trail_no_offline_time":
            {
                // As a new installation; the next rig sets it again.
                var off = await _h.PutAsync(_rig!.Location.Admin, "/api/cfg/settings/itg.mobile.max_offline_hours", new { layer = "tenant", value = 0, reason = "trail test" }, Ct);
                Assert.True(off.Status == HttpStatusCode.OK, off.Body);
                return [];
            }

            case "trail_new_notice":
                await _rig!.NoticeAsync();
                return [];
            case "trail_switch_off":
                await _rig!.SwitchOffAsync();
                return [];
            case "trail_licence":
                if ((bool)ask["on"]!)
                {
                    await fx.RestoreClaimsAsync(_h.Code, _claims!, CancellationToken.None);
                }
                else
                {
                    _claims = await fx.SetClaimAsync(_h.Code, "features", new JsonArray("platform.base", "hrm.core"), Ct);
                }

                return [];
            default:
                throw new InvalidOperationException("The trail scenario asked for something unknown: " + ask);
        }
    }
}
