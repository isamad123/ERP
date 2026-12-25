#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Separations;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.71c Build item 17 (FR-HRM-API-12, MOB-150, ONB-05, ONB-14 to -17, ERL-08, BR-14, AST-06): the exit, own-grievance and own-asset functions of the app's REAL client layer run under
/// Node against a real API host: the exit form is never read back, a grievance is nowhere in the phone's store and unknown to the person it is about, an asset is asked back once.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExitContractTests(TenancyFixture fx) : IAsyncLifetime
{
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

        _real = await ContractHosts.SharedAsync(fx, nameof(ExitContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
            Documents.DocumentTestServices.Register(services, _h.FilesRoot); // several services of the person's own pages need the file store
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "resignation_is_sent_taken_back_and_accepted_and_the_exit_form_is_never_read_back",
        "own_grievance_is_listed_without_its_words_and_never_reaches_the_store_or_another_phone",
        "own_asset_is_confirmed_and_asked_back_once",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-150")]
    [Trait("Requirement", "FR-HRM-ONB-05")]
    [Trait("Requirement", "FR-HRM-ERL-08")]
    [Trait("Requirement", "FR-HRM-AST-06")]
    public async Task FR_HRM_MOB_150_ERL_08_the_app_exit_grievance_and_asset_clients_keep_their_contract_with_the_server(string scenario)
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

    private Task<ExitPerson>? _person;

    private async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        switch ((string?)ask["kind"])
        {
            case "exit_setup":
                return await SetupAsync();
            case "exit_approve":
                var person = await _person!;
                await new ExitRig(_h).ApproveAsync(person, await _h.ScalarAsync<Guid>("select id from hrm.separations where employment_id = $1 and status = 'submitted'", Ct, person.Employment));
                return [];
            default:
                throw new InvalidOperationException("unknown ask " + ask["kind"]);
        }
    }

    private async Task<Guid> MadeAsync(Guid user, string path, object body)
    {
        var made = await _h.PostAsync(user, path, body, Ct);
        Assert.True(made.Status is HttpStatusCode.Created or HttpStatusCode.OK, path + ": " + made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    /// <summary>A person with a line manager, an offboarding checklist, a kind of grievance the line manager may read, and an issued laptop; and a colleague with a phone of their own.</summary>
    private async Task<JsonObject> SetupAsync()
    {
        ReportOrg.AvoidMidnight(_h);
        _person = new ExitRig(_h).PersonAsync();
        var person = await _person;
        var org = person.Org;
        var (otherEmployment, other) = await org.HireAsync("employee");
        var (_, intake) = await org.HireAsync("employee");
        var setUp = await _h.UserAsync(Ct);
        await _h.AssignAsync(setUp, await _h.RoleAsync(Ct, ["hrm.case_types.manage"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        await MadeAsync(setUp, "/api/hrm/case-types", new
        {
            companyId = org.Company, code = "c" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Workload", ur = "کام کا بوجھ" }, kind = "grievance", confidentiality = "standard",
            stages = new object[] { new { code = "intake", name = new { en = "Intake", ur = "وصولی" } }, new { code = "decision", name = new { en = "Decision", ur = "فیصلہ" }, decision = true } },
            outcomes = new object[] { new { code = "upheld", name = new { en = "Upheld", ur = "برقرار" } } },
            routing = new { intake = new[] { intake }, lineManagerSees = true, secondStep = false }, employeeMayRaise = true,
        });
        var type = await MadeAsync(org.Approver, "/api/hrm/assets/types", new { companyId = org.Company, code = "t" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Laptop", ur = "لیپ ٹاپ" }, kind = "asset", requiresAck = true });
        var asset = await MadeAsync(org.Approver, "/api/hrm/assets", new { companyId = org.Company, assetTypeId = type, tag = "LT-" + Guid.NewGuid().ToString("N")[..6], condition = "good" });
        var issue = await MadeAsync(org.Approver, $"/api/hrm/assets/{asset}/issue", new { employmentId = person.Employment });
        var (token, session) = await PhoneAsync(person.User);
        var (otherToken, otherSession) = await PhoneAsync(other);
        return new JsonObject
        {
            ["employeeToken"] = token, ["employeeSession"] = session.ToString(), ["otherToken"] = otherToken, ["otherSession"] = otherSession.ToString(), ["otherEmployment"] = otherEmployment.ToString(),
            ["lastDay"] = ReportOrg.Iso(org.Today.AddDays(20)), ["assetId"] = issue.ToString(),
        };
    }
}
