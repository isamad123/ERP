#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// Slice S1.71a Build item 6 (FR-HRM-API-12, MOB-100, -101, -140, NTF-13, MUX-11, OFF-03): the requests, helpdesk, announcements, poll, survey and search functions of the app's REAL
/// client layer run under Node against a real API host: a request and a ticket queued offline are made once, a letter request is never queued, and search finds only the person's own.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class EngageContractTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;
    private WebApplication _real = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "mge");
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

        _real = await ContractHosts.SharedAsync(fx, nameof(EngageContractTests), () => fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(_h.Clock);
            Documents.DocumentTestServices.Register(services, _h.FilesRoot); // the file store behind letters and policy files
        }, realAccess: true, realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0))));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static TheoryData<string> Cases() => ["request_and_ticket_written_offline_are_made_once", "announcements_polls_and_surveys_read_and_answer", "reads_of_a_person_with_nothing_yet", "notices_and_alert_choices"];

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Requirement", "FR-HRM-API-12")]
    [Trait("Requirement", "FR-HRM-MOB-100")]
    [Trait("Requirement", "FR-HRM-MOB-140")]
    [Trait("Requirement", "FR-HRM-NTF-13")]
    [Trait("Requirement", "FR-HRM-NTF-09")]
    [Trait("Requirement", "FR-HRM-NTF-04")]
    [Trait("Requirement", "FR-HRM-MUX-11")]
    public async Task FR_HRM_MOB_100_the_app_requests_and_news_clients_keep_their_contract_with_the_server(string scenario)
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

    private async Task<Guid> MadeAsync(Guid user, string path, object body)
    {
        var made = await _h.PostAsync(user, path, body, Ct);
        Assert.True(made.Status is HttpStatusCode.Created or HttpStatusCode.OK, path + ": " + made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        Assert.Equal("engage_setup", (string?)ask["kind"]);
        ReportOrg.AvoidMidnight(_h);
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (_, employee) = await org.HireAsync("employee");
        var (_, agent) = await org.HireAsync("employee");
        var hr = org.Approver;
        var today = org.Today;

        var queue = await MadeAsync(hr, "/api/hrm/helpdesk/queues", new { companyId = org.Company, code = "q" + Guid.NewGuid().ToString("N")[..8], name = new { en = "HR", ur = "ایچ آر" } });
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, $"/api/hrm/helpdesk/queues/{queue}/members/{agent}", new { }, Ct)).Status);
        var category = await MadeAsync(hr, "/api/hrm/helpdesk/categories", new { companyId = org.Company, code = "c" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payslip", ur = "پے سلپ" }, queueId = queue, responseHours = 8, resolutionHours = 40, hoursBasis = "calendar", routing = Array.Empty<object>() });

        const string engagement = "/api/hrm/engagement";
        var announcement = await MadeAsync(hr, engagement + "/announcements", new { companyId = org.Company, title = "Office closed", body = "<p>The office is closed.</p>", audienceRule = new { }, critical = true });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{engagement}/announcements/{announcement}/publish", new { }, Ct)).Status);
        var poll = await MadeAsync(hr, engagement + "/polls", new { companyId = org.Company, question = "Tea?", options = new[] { new { code = "yes", text = "Yes" }, new { code = "no", text = "No" } }, anonymous = true, audienceRule = new { }, closesOn = today.AddDays(3) });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{engagement}/polls/{poll}/open?rowVersion=1", new { }, Ct)).Status);
        var survey = await MadeAsync(hr, engagement + "/surveys", new { companyId = org.Company, kind = "pulse", title = "Pulse", anonymous = true, segmentRule = new { }, opensOn = today, closesOn = today.AddDays(3), questions = new[] { new { code = "q1", text = "Work?", type = "rating" } } });
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(hr, $"{engagement}/surveys/{survey}/open?rowVersion=1", new { }, Ct)).Status);

        var kinds = await _h.GetAsync(employee, "/api/hrm/me/service-kinds", Ct);
        var letter = kinds.Json.GetProperty("items").EnumerateArray().First(k => k.GetProperty("isLetter").GetBoolean()).GetProperty("code").GetString();
        var (token, session) = await PhoneAsync(employee);
        // Part G12: one notice of the person's own for the notices scenario (no worker runs beside this host).
        await _h.ExecAsync("""
            insert into ntf.in_app_items (id, user_id, event_code, title, body, link, event_group, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'workflow.request_approved', 'Your request was approved', 'Open it to see the details.', '/approvals', 'my_requests', $3, $2, $3, $2)
            """, Ct, Guid.CreateVersion7(), employee, _h.Clock.UtcNow);
        return new JsonObject
        {
            ["employeeToken"] = token,
            ["employeeSession"] = session.ToString(),
            ["categoryId"] = category.ToString(),
            ["letterKind"] = letter,
            ["announcementId"] = announcement.ToString(),
            ["pollId"] = poll.ToString(),
            ["surveyId"] = survey.ToString(),
        };
    }
}
