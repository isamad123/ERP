using System.Linq.Expressions;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>The shipped status model (embedded <c>Access/task-status-model.json</c>), loaded once and checked when loaded (R-991).</summary>
internal static class TaskModel
{
    public static TaskStateMachine Machine { get; } = TaskStateMachine.Load(Embedded("Erp.Hrm.Infrastructure.Access.task-status-model.json"));

    private static string Embedded(string name)
    {
        using var stream = typeof(TaskModel).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// How a task is located for data scopes (R-992): through its assignees' employments, under the resource <c>hrm.tasks</c>, so a role's scope for the task
/// permissions (own, direct team, subtree, company) decides over the people the task is for. A draft without assignees is located by its company and unit.
/// </summary>
internal static class TaskScope
{
    public static ScopeTarget<TaskAssignee> Assignees { get; } = new(
        "hrm.tasks",
        new Dictionary<ScopeDimension, Expression<Func<TaskAssignee, Guid?>>>
        {
            [ScopeDimension.Company] = a => a.CompanyId,
            [ScopeDimension.Employment] = a => a.EmploymentId,
        },
        new Dictionary<string, Expression<Func<TaskAssignee, string?>>>());

    /// <summary>The action of a permission code (<c>hrm.tasks.assign</c> → <c>assign</c>), the name scope rules use.</summary>
    public static string ActionOf(string permission) => permission[(permission.LastIndexOf('.') + 1)..];
}

/// <summary>Writing a task's history and its outbox events (ids and codes only, FR-HRM-TFA-70).</summary>
internal static class TaskHistory
{
    public static TaskActivity Add(HrmDbContext db, WorkTask task, string kind, Guid? actor, DateTimeOffset capturedAt, DateTimeOffset receivedAt, DateTimeOffset now,
        string? from = null, string? to = null, string? reason = null, string? comment = null, string visibility = "all", int? workMinutes = null, object? details = null,
        Guid? deviceId = null, string? clientKey = null, Guid? id = null)
    {
        var row = new TaskActivity
        {
            Id = id ?? Guid.CreateVersion7(now),
            CompanyId = task.CompanyId,
            TaskId = task.Id,
            Kind = kind,
            ActorUserId = actor,
            CapturedAt = capturedAt,
            ReceivedAt = receivedAt,
            FromStatus = from,
            ToStatus = to,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            Visibility = visibility,
            WorkMinutes = workMinutes,
            Details = details is null ? null : JsonSerializer.SerializeToDocument(details, JsonSerializerOptions.Web),
            DeviceId = deviceId,
            ClientKey = clientKey,
            CreatedAt = now,
            CreatedBy = actor ?? Erp.BuildingBlocks.Application.Security.PublicRequestActor.SystemUserId,
        };
        db.Add(row);
        return row;
    }

    public static void Raise(HrmDbContext db, string type, WorkTask task, DateTimeOffset now, Guid actor, IReadOnlyDictionary<string, object?> extra)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["task_id"] = task.Id,
            ["task_no"] = task.TaskNo,
            ["company_id"] = task.CompanyId,
            ["status"] = task.Status,
            ["link"] = "/tasks/" + task.Id.ToString("D"),
        };
        foreach (var (k, v) in extra)
        {
            payload[k] = v;
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = type,
            AggregateType = TaskNames.AggregateType,
            AggregateId = task.Id,
            Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });
    }
}

/// <summary>The sealed assigned point of a task or a field-duty area: JSON <c>{"lat", "lon"}</c> at six decimals under the customer's key.</summary>
internal static class TaskPlaceCodec
{
    public static byte[] Seal(GeoPoint point, IFieldEncryptor enc, string purpose) =>
        enc.Encrypt(System.Text.Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject { ["lat"] = Math.Round(point.Latitude, 6), ["lon"] = Math.Round(point.Longitude, 6) }.ToJsonString()), purpose);

    public static GeoPoint Open(byte[] sealedPoint, IFieldEncryptor enc, string purpose)
    {
        using var doc = JsonDocument.Parse(enc.Decrypt(sealedPoint, purpose));
        return new GeoPoint(doc.RootElement.GetProperty("lat").GetDecimal(), doc.RootElement.GetProperty("lon").GetDecimal());
    }
}
