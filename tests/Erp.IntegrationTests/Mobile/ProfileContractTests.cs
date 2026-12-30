#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.68c Build item 18 (FR-HRM-API-12, MOB-60 to -63, -70, -73, FR-XM-32, GHR-02, MUX-08; R-1118): the profile, documents and letters of the app's REAL client layer
/// (<c>mobile/packages/api-client/src/profile.ts</c> and <c>documents.ts</c>) run under Node against a real API host of a customer with two employees (one with a pay account), each with
/// a device-bound phone session: the profile and its summary, the pay account masked and revealed only after a fresh proof, change requests that apply or wait, the photo through the
/// resumable upload, the vault and the letters, and the server's refusals as the app reads them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ProfileContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;
    private Guid _company;
    private Guid _admin;
    private (Guid OrgUnit, Guid Branch) _place;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mgl");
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

        _real = await ContractHosts.SharedAsync(fx, nameof(ProfileContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
            Documents.DocumentTestServices.Register(services, _h.FilesRoot); // the file store: photos, proofs and the vault's files are real uploads
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "profile_summary_pay_account_and_reveal", "own_bank_request_waits_and_is_taken_back", "profile_changes_photo_and_withdraw", "documents_and_letters",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-60")]
    [Trait("Requirement", "FR-HRM-MOB-61")]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-HRM-MOB-63")]
    [Trait("Requirement", "FR-HRM-MOB-70")]
    public async Task FR_HRM_MOB_60_the_app_profile_and_documents_client_keeps_its_contract_with_the_server(string scenario)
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

    private async Task<Guid> HireAsync(Guid user)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(_admin, "/api/hrm/employments", EmploymentTestSupport.HireBody(_company, _place, person: person, joining: Iso(Today.AddYears(-2))), Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var id = answer.Json.GetProperty("id").GetGuid();
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, id, user);
        return id;
    }

    /// <summary>A valid Pakistani IBAN of its own (24 characters, check digits computed), so tests never share an account.</summary>
    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }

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
            case "profile_setup":
            {
                _company = await _h.CompanyAsync(Ct);
                _place = await _h.PlaceAsync(_company, Ct);
                _admin = await _h.UserAsync(Ct, null, "hr_admin");
                // Pay accounts of this company apply at once (the second person's approval is not what this contract is about).
                var tenantAdmin = await _h.UserAsync(Ct, null, "tenant_admin");
                var second = await _h.UserAsync(Ct, null, "tenant_admin");
                var off = await _h.PutAsync(tenantAdmin, "/api/cfg/settings/hrm.bank_accounts.requires_approval", new { layer = "company", scopeId = _company, value = false, reason = "test" }, Ct);
                Assert.True(off.Status == HttpStatusCode.Accepted, off.Body);
                Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{off.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
                await using (var owner = await _h.OwnerAsync(null, Ct))
                {
                    await AccessHarness.ExecAsync(owner, """
                        insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                        values ($1, 'PCONTRACT', '{"en":"Contract Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
                        """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
                }

                var bank = await _h.ScalarAsync<Guid>("select id from ref.banks where code = 'PCONTRACT'", Ct);
                var employeeUser = await _h.UserAsync(Ct, null, "employee");
                var employment = await HireAsync(employeeUser);
                var strangerUser = await _h.UserAsync(Ct, null, "employee");
                await HireAsync(strangerUser);
                var iban = NewIban();
                var add = await _h.PostAsync(_admin, $"/api/hrm/employments/{employment}/bank-accounts", new
                {
                    changes = new[] { new { action = "add", paymentMode = "bank_transfer", bankId = bank, accountTitle = "Ayesha Khan", iban, splitKind = "remainder", validFrom = Iso(Today.AddDays(-30)) } },
                    reason = "salary account",
                }, Ct);
                Assert.True(add.Status is HttpStatusCode.OK or HttpStatusCode.Created, add.Body);
                var account = await _h.ScalarAsync<Guid>("select id from hrm.employee_bank_accounts where employment_id = $1", Ct, employment);
                var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
                var (employeeToken, employeeSession) = await PhoneAsync(employeeUser);
                var (strangerToken, strangerSession) = await PhoneAsync(strangerUser);
                return new JsonObject
                {
                    ["employeeToken"] = employeeToken,
                    ["employeeSession"] = employeeSession.ToString(),
                    ["strangerToken"] = strangerToken,
                    ["strangerSession"] = strangerSession.ToString(),
                    ["employmentId"] = employment.ToString(),
                    ["personId"] = person.ToString(),
                    ["accountId"] = account.ToString(),
                    ["iban"] = iban,
                    ["today"] = Iso(Today),
                };
            }

            case "profile_step_up":
            {
                // The person proved the password again a moment ago (the phone's `POST /api/iam/step-up`); the contract only needs the server to see a fresh proof on that session.
                await _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, Guid.Parse((string)ask["session"]!), _h.Clock.UtcNow);
                return new JsonObject { ["ok"] = true };
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
