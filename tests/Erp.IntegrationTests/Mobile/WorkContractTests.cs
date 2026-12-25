#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.71b Build item 12 (FR-HRM-API-12, MOB-120, MOB-130, LND-10, PRF-11; R-1502): the learning and performance functions of the app's REAL client layer
/// (<c>mobile/packages/api-client/src/learning.ts</c> and <c>performance.ts</c>) run under Node against a real API host of a customer with an HR user, an approver, an employee with
/// a device-bound phone session, a course and an open session: the person's own learning, the catalogue, the server's enrolment check, a request that waits for approval,
/// a second request refused, the approval by HR, a withdrawal, and the performance reads of a person who is in no cycle.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WorkContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;
    private Guid _approver;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mgw");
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

        _real = await ContractHosts.SharedAsync(fx, nameof(WorkContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "learning_catalogue_check_request_approve_and_withdraw", "performance_reads_of_a_person_in_no_cycle",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-120")]
    [Trait("Requirement", "FR-HRM-MOB-130")]
    [Trait("Requirement", "FR-HRM-LND-10")]
    public async Task FR_HRM_MOB_120_the_app_learning_and_performance_clients_keep_their_contract_with_the_server(string scenario)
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
            case "work_setup":
            {
                var company = await _h.CompanyAsync(Ct);
                var place = await _h.PlaceAsync(company, Ct);
                var hr = await _h.UserAsync(Ct);
                var every = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
                await _h.AssignAsync(hr, await _h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
                _approver = await _h.UserAsync(Ct, null, "hr_admin");
                var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
                var hired = await _h.PostAsync(hr, "/api/hrm/employments", new
                {
                    personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(Today.AddYears(-1)),
                    assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", managerEmploymentId = (Guid?)null },
                }, Ct);
                Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
                var employment = hired.Json.GetProperty("id").GetGuid();
                var employee = await _h.UserAsync(Ct, null, "employee");
                await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, employee, employment);
                var course = await _h.PostAsync(hr, "/api/hrm/courses", new
                {
                    companyId = company, code = "CTC" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), nameI18n = new { en = "Contract course", ur = "کورس" }, delivery = "classroom", provider = "Academy",
                    durationHours = 8m, costPerParticipant = 0m, currencyCode = "PKR", competencies = new[] { "leadership" }, isActive = true,
                }, Ct);
                Assert.True(course.Status == HttpStatusCode.Created, course.Body);
                var courseId = course.Json.GetProperty("id").GetGuid();
                var start = _h.Clock.UtcNow.AddDays(5);
                var made = await _h.PostAsync(hr, "/api/hrm/learning/sessions", new { courseId, startAt = start, endAt = start.AddHours(8), venue = "Hall 1", trainer = "Ms Trainer", capacity = 5 }, Ct);
                Assert.True(made.Status == HttpStatusCode.Created, made.Body);
                var sessionId = made.Json.GetProperty("id").GetGuid();
                var opened = await _h.PostAsync(hr, $"/api/hrm/learning/sessions/{sessionId}/open", new { }, Ct);
                Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
                var (token, session) = await PhoneAsync(employee);
                return new JsonObject
                {
                    ["employeeToken"] = token,
                    ["employeeSession"] = session.ToString(),
                    ["courseId"] = courseId.ToString(),
                    ["sessionId"] = sessionId.ToString(),
                };
            }

            case "work_approve":
            {
                var enrolment = Guid.Parse((string)ask["enrolmentId"]!);
                var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.session_enrollments where id = $1", Ct, enrolment);
                var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);
                var done = await _h.PostAsync(_approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
                Assert.True(done.Status == HttpStatusCode.OK, done.Body);
                return new JsonObject { ["approved"] = true };
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
