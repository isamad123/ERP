#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.68b Build item 12 (FR-HRM-API-12, MOB-50 to -52, LVE-04, LVE-17, FR-XM-32, MUX-08; R-1019, R-1077): the leave functions of the app's REAL client layer
/// (<c>mobile/packages/api-client/src/leave.ts</c>) run under Node against a real API host of a customer with an employee, a line manager, a leave type with a policy and a granted
/// balance, each with a device-bound phone session: the summary and the history, the effect on the balance before sending, applying and tracking, a draft changed and sent, a
/// person who cannot decide their own request, the line manager's page and decision, and the server's refusals as the app reads them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LeaveContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;
    private Guid _company;
    private Guid _admin;
    private (Guid OrgUnit, Guid Branch) _place;
    private Guid _manager;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mgl");
        _h.Clock.ResetClearOfYearEnd(20); // the scenarios ask for leave some days ahead of the day the balance was granted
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

        _real = await ContractHosts.SharedAsync(fx, nameof(LeaveContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string> Cases() =>
    [
        "leave_summary_preview_apply_and_track", "leave_draft_send_and_manager_decides", "leave_refusals_are_readable", "leave_question_is_asked_and_answered",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-50")]
    [Trait("Requirement", "FR-HRM-MOB-51")]
    [Trait("Requirement", "FR-HRM-MOB-52")]
    [Trait("Requirement", "FR-HRM-LVE-17")]
    public async Task FR_HRM_MOB_50_the_app_leave_client_keeps_its_contract_with_the_server(string scenario)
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

    private async Task<Guid> HireAsync(Guid user, Guid? manager)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(_admin, "/api/hrm/employments", EmploymentTestSupport.HireBody(_company, _place, person: person, joining: Iso(Today.AddYears(-2)), manager: manager), Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var id = answer.Json.GetProperty("id").GetGuid();
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, id, user);
        return id;
    }

    private async Task<Guid> TypeAsync(string code)
    {
        var body = new Dictionary<string, object?>
        {
            ["companyId"] = _company, ["code"] = code, ["nameI18n"] = new { en = "Leave " + code, ur = "رخصت " + code }, ["isPaid"] = true, ["counting"] = "working_days",
            ["unit"] = "half_day", ["requiresDocument"] = false, ["isCompOff"] = false, ["isUnpaidDeduction"] = false,
        };
        var answer = await _h.PostAsync(_admin, "/api/hrm/leave-types", body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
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
            case "leave_setup":
            {
                _company = await _h.CompanyAsync(Ct);
                _place = await _h.PlaceAsync(_company, Ct);
                _admin = await _h.UserAsync(Ct, null, "hr_admin");
                // Gap part G16 (B84, R-3848): the app cannot send the customer's own fields, so a compulsory one on leave requests must not stop any of these phone requests.
                var tenantAdmin = await _h.UserAsync(Ct, null, "tenant_admin");
                var own = await _h.PostAsync(tenantAdmin, "/api/cfg/custom-fields", new { entityType = "hrm.leave_requests", fieldKey = "g16_" + Guid.NewGuid().ToString("N")[..8], dataType = "text", label = new { en = "Own" }, isRequired = true }, Ct);
                Assert.True(own.Status == HttpStatusCode.Created, own.Body);
                var managerUser = await _h.UserAsync(Ct, null, "line_manager");
                _manager = await HireAsync(managerUser, null);
                var employeeUser = await _h.UserAsync(Ct, null, "employee");
                var employment = await HireAsync(employeeUser, _manager);
                var typeId = await TypeAsync("CTA");
                var noPolicy = await TypeAsync("CTN");
                var from = new DateOnly(Today.Year - 4, 1, 1);
                var rules = new[] { new Dictionary<string, object?> { ["leaveType"] = "CTA", ["entitlement"] = new { model = "manual" } } };
                var (policy, _) = await _h.ActivePolicyAsync(_admin, _company, "leave", new { types = rules }, from, Ct);
                var set = await _h.ActivateSetAsync(_admin, _company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]));
                Assert.True(set.Status == HttpStatusCode.OK, set.Body);
                var grant = await _h.PostAsync(_admin, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = typeId, kind = "grant", quantity = 10m, entryDate = Iso(Today), reason = "Contract test" }, Ct);
                Assert.True(grant.Status == HttpStatusCode.Created, grant.Body);
                var (employeeToken, employeeSession) = await PhoneAsync(employeeUser);
                var (managerToken, managerSession) = await PhoneAsync(managerUser);
                return new JsonObject
                {
                    ["employeeToken"] = employeeToken,
                    ["employeeSession"] = employeeSession.ToString(),
                    ["managerToken"] = managerToken,
                    ["managerSession"] = managerSession.ToString(),
                    ["typeId"] = typeId.ToString(),
                    ["noPolicyTypeId"] = noPolicy.ToString(),
                    ["today"] = Iso(Today),
                };
            }

            case "leave_task":
            {
                var request = Guid.Parse((string)ask["requestId"]!);
                var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.leave_requests where id = $1", Ct, request);
                var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at desc limit 1", Ct, instance);
                return new JsonObject { ["taskId"] = task.ToString() };
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
