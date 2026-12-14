#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Tasks;

/// <summary>
/// A company for field tasks (slice S1.67a): the S1.30b company rig (HR with every HR permission, an HR administrator who decides reviews by the route's fallback), a line
/// manager with two employees in their direct team, and a second manager with an employee in another team (outside the first manager's scope). Types are made through the
/// API by HR; tasks are drafted and assigned by the first manager.
/// </summary>
internal sealed class TaskRig
{
    public const string Tasks = "/api/hrm/tasks";

    private readonly AccessHarness _h;

    private TaskRig(AccessHarness h, ReportOrg org) => (_h, Org) = (h, org);

    public ReportOrg Org { get; }

    public Guid Manager { get; private set; }

    public Guid ManagerUser { get; private set; }

    public Guid Employee { get; private set; }

    public Guid EmployeeUser { get; private set; }

    public Guid Colleague { get; private set; }

    public Guid ColleagueUser { get; private set; }

    public Guid OtherManager { get; private set; }

    public Guid OtherManagerUser { get; private set; }

    public Guid Outsider { get; private set; }

    public Guid OutsiderUser { get; private set; }

    /// <summary>The HR administrator (role hr_admin, no employment): the review step's fallback when no reviewer is resolved.</summary>
    public Guid Approver => Org.Approver;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<TaskRig> CreateAsync(AccessHarness h)
    {
        ArgumentNullException.ThrowIfNull(h);
        ReportOrg.AvoidMidnight(h);
        var rig = new TaskRig(h, await ReportOrg.CreateAsync(h, withPolicy: false));
        (rig.Manager, rig.ManagerUser) = await rig.Org.HireAsync("line_manager");
        (rig.Employee, rig.EmployeeUser) = await rig.Org.HireAsync("employee", rig.Manager);
        (rig.Colleague, rig.ColleagueUser) = await rig.Org.HireAsync("employee", rig.Manager);
        (rig.OtherManager, rig.OtherManagerUser) = await rig.Org.HireAsync("line_manager");
        (rig.Outsider, rig.OutsiderUser) = await rig.Org.HireAsync("employee", rig.OtherManager);
        return rig;
    }

    public static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..10];

    /// <summary>A task type made by HR; answers its code.</summary>
    public async Task<string> TypeAsync(object? locationPolicy = null, object? evidence = null, object[]? checkpoints = null, string mode = "each", string reviewerRule = "line_manager",
        bool ordered = false, bool fieldDuty = false)
    {
        var code = Code("t");
        var made = await _h.PostAsync(Org.Hr, "/api/hrm/task-types", new
        {
            companyId = Org.Company, code, name = new { en = "Site visit " + code, ur = "سائٹ کا دورہ " + code }, locationPolicy = locationPolicy ?? new { }, evidenceRules = evidence ?? new { },
            checkpoints = checkpoints ?? Array.Empty<object>(), checkpointsOrdered = ordered, completionMode = mode, reviewerRule, fieldDuty,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return code;
    }

    /// <summary>A draft made by <paramref name="user"/> (the first manager by default), due in two days.</summary>
    public async Task<Answer> DraftAsync(string typeCode, Guid? user = null, object? extra = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["companyId"] = Org.Company,
            ["typeCode"] = typeCode,
            ["title"] = "Inspect the meter",
            ["instructions"] = "Read the meter and photograph it.",
            ["priority"] = "high",
            ["dueAt"] = _h.Clock.UtcNow.AddDays(2),
        };
        if (extra is not null)
        {
            foreach (var p in JsonSerializer.SerializeToElement(extra, JsonSerializerOptions.Web).EnumerateObject())
            {
                body[p.Name] = p.Value;
            }
        }

        return await _h.PostAsync(user ?? ManagerUser, Tasks, body, Ct);
    }

    public async Task<Guid> AssignedAsync(string typeCode, params Guid[] employments)
    {
        var draft = await DraftAsync(typeCode);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var id = draft.Json.GetProperty("id").GetGuid();
        var assigned = await AssignAsync(id, employments);
        Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
        return id;
    }

    public Task<Answer> AssignAsync(Guid task, Guid[] employments, Guid? user = null) =>
        _h.PostAsync(user ?? ManagerUser, $"{Tasks}/{task}/assign", new { assignees = employments.Select(e => new { kind = "employee", id = e }).ToArray() }, Ct);

    public Task<Answer> ActAsync(Guid user, Guid task, string action, object? body = null) => _h.PostAsync(user, $"{Tasks}/{task}/{action}", body ?? new { }, Ct);

    public Task<Answer> GetAsync(Guid user, Guid task) => _h.GetAsync(user, $"{Tasks}/{task}", Ct);

    public async Task<string> StatusAsync(Guid task) => await _h.ScalarAsync<string>("select status from hrm.tasks where id = $1", Ct, task);

    /// <summary>The employee takes the task from assigned to in progress.</summary>
    public async Task StartedAsync(Guid user, Guid task)
    {
        var ack = await ActAsync(user, task, "acknowledge");
        Assert.True(ack.Status == HttpStatusCode.OK, ack.Body);
        var start = await ActAsync(user, task, "start");
        Assert.True(start.Status == HttpStatusCode.OK, start.Body);
    }

    /// <summary>A file attached to the task through the kernel's attachment route, as the user, of the given kind.</summary>
    public async Task<(HttpStatusCode Status, Guid? Id, string Body)> UploadAsync(Guid user, Guid task, byte[] content, string fileName, string contentType, string documentType)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent
        {
            { new StringContent("hrm.tasks"), "OwnerType" }, { new StringContent(task.ToString()), "OwnerId" }, { new StringContent("false"), "IsSensitive" }, { new StringContent(documentType), "DocumentType" },
        };
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "File", fileName);
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Guid? id = response.StatusCode == HttpStatusCode.Created ? JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid() : null;
        return (response.StatusCode, id, text);
    }

    /// <summary>The pending approval task of the task's review and who holds it (empty: the HR administrators' role).</summary>
    public async Task<(Guid WfTask, Guid Assignee)> ReviewTaskAsync(Guid task)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await using var command = new NpgsqlCommand("""
            select t.id, coalesce(t.assignee_user_id, '00000000-0000-0000-0000-000000000000'::uuid) from wf.workflow_tasks t join hrm.tasks k on k.workflow_instance_id = t.instance_id
            where k.id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = task });
        await using var r = await command.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct), "a pending review");
        return (r.GetGuid(0), r.GetGuid(1));
    }

    /// <summary>A task action sent from a phone with an idempotency key and capture time (S1.61 receipt filter).</summary>
    public async Task<Answer> PhoneAsync(string token, Guid task, string action, object body, string key, DateTimeOffset? capturedAt = null)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), token);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Tasks}/{task}/{action}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key);
        if (capturedAt is { } c)
        {
            request.Headers.Add("X-Captured-At", c.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }

        request.Headers.Add("X-Device-Time", _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        var answer = new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        return answer;
    }

    /// <summary>A registered phone and a device-bound session of the user (S1.61a), as the S1.64b location rig makes them.</summary>
    public async Task<string> PhoneTokenAsync(Guid user)
    {
        var device = Guid.CreateVersion7();
        var session = Guid.CreateVersion7();
        var now = _h.Clock.UtcNow;
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Test phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, Ct, device, user, "t-" + Guid.NewGuid().ToString("N"), now);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, Ct, session, user, now, now.AddDays(30), "r-" + Guid.NewGuid().ToString("N"), device);
        return _h.Fixture.SessionToken(_h.Code, user, session, device);
    }

    public static byte[] Photo() => File.ReadAllBytes(Path.Combine(RepositoryLayoutRoot(), "tests/Erp.UnitTests/Tasks/Files/gps-photo.jpg"));

    private static string RepositoryLayoutRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
