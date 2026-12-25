#pragma warning disable CA1861 // literal test data arrays, each used once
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
/// Slice S1.69d item 23 (FR-HRM-API-12, MUX-02, WSP-06, -07, -27, -28, -32, -33; R-1579): the role workspaces of the app's REAL client layer (<c>mobile/packages/api-client/src/workspace.ts</c>) run under Node
/// against a real API host of a customer with six employees and an HR administrator on a device-bound phone session: the switches, the executive dashboard with its floor, what the phone may
/// keep of it, the definitions, the team's day, the inbox, the HR queues and the refusals of a bulk approval as the server words them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WorkspaceContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int People = 6;
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mgx");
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

        _real = await ContractHosts.SharedAsync(fx, nameof(WorkspaceContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "workspace_flags_and_the_reads_of_the_three_workspaces", "executive_dashboard_is_the_servers_and_only_its_cacheable_tiles_are_kept", "bulk_refusals_are_the_servers_and_have_plain_words",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MUX-02")]
    [Trait("Requirement", "FR-HRM-WSP-32")]
    public async Task FR_HRM_MUX_02_the_app_workspace_client_keeps_its_contract_with_the_server(string scenario)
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

    /// <summary>A registered phone and a device-bound session of a user, valid for days on the harness clock (S1.61a), as the app signs in.</summary>
    private async Task<(string Token, Guid Session)> PhoneAsync(Guid user)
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
        return (_h.Fixture.SessionToken(_h.Code, user, session, device), session);
    }

    private async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        switch ((string?)ask["kind"])
        {
            case "workspace_setup":
            {
                var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
                for (var i = 0; i < People; i++)
                {
                    await org.HireAsync();
                }

                var hr = await _h.UserAsync(Ct, null, "hr_admin", "employee"); // an HR administrator is also an employee (own delegations, own tasks)
                var (token, session) = await PhoneAsync(hr);
                return new JsonObject { ["hrToken"] = token, ["hrSession"] = session.ToString(), ["people"] = People };
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
