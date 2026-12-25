#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tasks;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.70a Build item 6 (FR-HRM-API-12, TFA-25 to -28, -30, -36, MOB-90, OFF-03, OFF-05, OFF-07, MUX-08, ONB-15; R-1237): the field task functions of the app's REAL client layer
/// (<c>mobile/packages/api-client/src/tasks.ts</c>, with the outbox and the offline store of S1.65c) run under Node against a real API host of a customer with a line manager, an employee
/// and a colleague, a task type with a required checkpoint and tasks assigned to them, each phone with a device-bound session: the person's own list and detail, actions captured with no
/// connection and replayed once, a task cancelled while the person was away (the server's version wins and the text is kept), and the server's refusals as the app reads them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;
    private TaskRig? _rig;
    private LocationRig? _geo;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "tcn");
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

        _real = await ContractHosts.SharedAsync(fx, nameof(TaskContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
            Documents.DocumentTestServices.Register(services, _h.FilesRoot); // S1.70b: the task's evidence files are real uploads
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() =>
    [
        "tasks_list_detail_and_queued_actions_replay_once", "tasks_cancelled_while_offline_is_a_conflict_with_the_text_kept", "tasks_refusals_blockers_and_handover_are_readable",
        "tasks_location_events_notice_and_out_of_area_reason", "tasks_evidence_upload_resumes_and_the_photo_reaches_the_server_without_its_position",
        "tasks_progress_with_a_photo_on_a_task_cancelled_meanwhile_is_the_changed_answer",
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-TFA-25")]
    [Trait("Requirement", "FR-HRM-TFA-26")]
    [Trait("Requirement", "FR-HRM-OFF-07")]
    [Trait("Requirement", "FR-HRM-MOB-90")]
    [Trait("Requirement", "FR-HRM-MOB-91")]
    [Trait("Requirement", "FR-HRM-MOB-93")]
    [Trait("Requirement", "FR-HRM-TFA-35")]
    [Trait("Requirement", "FR-HRM-TFA-64")]
    [Trait("Requirement", "FR-HRM-OFF-13")]
    public async Task FR_HRM_MOB_90_the_app_task_client_keeps_its_contract_with_the_server(string scenario)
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
            case "tasks_setup":
            {
                var rig = _rig = await TaskRig.CreateAsync(_h);
                var type = await rig.TypeAsync(checkpoints: [new { title = "Open the door", required = true, evidenceKinds = Array.Empty<string>() }]);
                var a = await rig.AssignedAsync(type, rig.Employee);
                var b = await rig.AssignedAsync(await rig.TypeAsync(), rig.Employee);
                var colleague = await rig.AssignedAsync(await rig.TypeAsync(), rig.Colleague);
                var checkpoint = await _h.ScalarAsync<Guid>("select id from hrm.task_checkpoints where task_id = $1", Ct, a);
                var token = await rig.PhoneTokenAsync(rig.EmployeeUser);
                var session = await _h.ScalarAsync<Guid>("select id from iam.sessions where user_id = $1 order by issued_at desc limit 1", Ct, rig.EmployeeUser);
                return new JsonObject
                {
                    ["employeeToken"] = token,
                    ["employeeSession"] = session.ToString(),
                    ["taskA"] = a.ToString(),
                    ["checkpointA"] = checkpoint.ToString(),
                    ["taskB"] = b.ToString(),
                    ["taskColleague"] = colleague.ToString(),
                    ["blocker"] = "site_closed",
                };
            }

            case "tasks_evidence_setup":
            {
                // S1.70b: the S1.64 location rig (a factory site, location switched on with a retention, a phone session) with the notice published but not yet accepted by the
                // employee; a task type that notes the position at the start and the submission, flags an event outside the 50 m around the assigned point with a reason, and
                // asks for a photograph and the recipient's signature; one such task assigned to the employee and accepted.
                var geo = _geo = await LocationRig.CreateAsync(_h, notice: false);
                await geo.PublishNoticeAsync("Where your position is noted");
                var code = TaskRig.Code("e");
                var type = await _h.PostAsync(geo.Org.Hr, "/api/hrm/task-types", new
                {
                    companyId = geo.Org.Company, code, name = new { en = "Meter visit " + code },
                    locationPolicy = new { events = new[] { "start", "submission" }, outOfArea = "flag" }, evidenceRules = new { photos = 1, signature = true },
                }, Ct);
                Assert.True(type.Status == HttpStatusCode.Created, type.Body);
                var draft = await _h.PostAsync(geo.ManagerUser, TaskRig.Tasks, new
                {
                    companyId = geo.Org.Company, typeCode = code, title = "Read the meter", dueAt = _h.Clock.UtcNow.AddDays(1),
                    assignedLocation = new { latitude = LocationRig.Centre.Lat, longitude = LocationRig.Centre.Lon, radiusM = 50m },
                }, Ct);
                Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
                var task = draft.Json.GetProperty("id").GetGuid();
                var assigned = await _h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{task}/assign", new { assignees = new[] { new { kind = "employee", id = geo.Employment } } }, Ct);
                Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
                var ack = await _h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/acknowledge", new { }, Ct);
                Assert.True(ack.Status == HttpStatusCode.OK, ack.Body);
                return new JsonObject
                {
                    ["employeeToken"] = geo.PhoneToken,
                    ["employeeSession"] = geo.Session.ToString(),
                    ["task"] = task.ToString(),
                    ["companyId"] = geo.Org.Company.ToString(),
                    ["centre"] = new JsonObject { ["latitude"] = LocationRig.Centre.Lat, ["longitude"] = LocationRig.Centre.Lon },
                    ["north200"] = new JsonObject { ["latitude"] = LocationRig.North(200m).Lat, ["longitude"] = LocationRig.North(200m).Lon },
                };
            }

            case "tasks_evidence_cancel":
            {
                var geo = _geo ?? throw new InvalidOperationException("tasks_evidence_setup first");
                var cancelled = await _h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{(string)ask["taskId"]!}/cancel", new { reason = "Not needed" }, Ct);
                Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
                return new JsonObject();
            }

            case "tasks_cancel":
            {
                var rig = _rig ?? throw new InvalidOperationException("tasks_setup first");
                var cancelled = await rig.ActAsync(rig.ManagerUser, Guid.Parse((string)ask["taskId"]!), "cancel", new { reason = "Not needed" });
                Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
                return new JsonObject();
            }

            default:
                throw new InvalidOperationException("The contract runner asked for something unknown: " + ask["kind"]);
        }
    }
}
