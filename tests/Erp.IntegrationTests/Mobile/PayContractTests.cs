using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.68d Build items 18, 20 and 22 (FR-HRM-API-12, MOB-80, MOB-81, PAY-40, MSEC-09, MD-27; R-1210 to R-1215): the pay functions of the app's REAL client layer
/// (<c>mobile/packages/api-client/src/pay.ts</c>) run under Node against a real API host of a customer with a locked payroll run and the payslips of two employees (made by the real
/// payslip job and PDF engine of S1.40b), each with a device-bound phone session: the summary and the file behind a fresh proof, exact amounts, another person's payslip "not found",
/// the proof running out, and the cache rule.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mgp");
        _h.Clock.Reset();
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

        _real = await ContractHosts.SharedAsync(fx, nameof(PayContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
            Documents.DocumentTestServices.Register(services, _h.FilesRoot); // the payslip files the worker made are read from the same store
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() => ["pay_summary_step_up_payslip_file_and_another_persons_slip"];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-80")]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    [Trait("Requirement", "FR-HRM-PAY-40")]
    public async Task FR_HRM_MOB_80_the_app_pay_client_keeps_its_contract_with_the_server(string scenario)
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

    /// <summary>A registered, trusted phone and a device-bound session of a user (S1.61a), valid for days on the harness clock, as the app signs in.</summary>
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
            case "pay_setup":
            {
                var r = await PayslipRig.CreateAsync(_h, fx);
                Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync()).Status);
                await r.JobsAsync();
                var (employeeToken, employeeSession) = await PhoneAsync(r.UserA);
                var (strangerToken, strangerSession) = await PhoneAsync(r.UserB);
                return new JsonObject
                {
                    ["employeeToken"] = employeeToken,
                    ["employeeSession"] = employeeSession.ToString(),
                    ["strangerToken"] = strangerToken,
                    ["strangerSession"] = strangerSession.ToString(),
                    ["employmentId"] = r.A.ToString(),
                    ["slipId"] = (await r.SlipAsync(r.A)).ToString(),
                    ["strangerSlipId"] = (await r.SlipAsync(r.B)).ToString(),
                    ["net"] = (await r.Pay.NetAsync(r.Run, r.A)).ToString("0.0000", CultureInfo.InvariantCulture),
                };
            }

            case "pay_step_up":
            {
                // The person proved the password again (the phone's `POST /api/iam/step-up`), now or some minutes ago: the contract needs the server to see that proof on the session.
                var ago = TimeSpan.FromMinutes((int?)ask["minutesAgo"] ?? 0);
                await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, Guid.Parse((string)ask["session"]!), _h.Clock.UtcNow - ago);
                return new JsonObject { ["ok"] = true };
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
