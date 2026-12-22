using System.Linq.Expressions;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>The shipped status model (embedded <c>Access/task-status-model.json</c>), loaded once and checked when loaded (R-991).</summary>
internal static class TaskModel
{
    public static TaskStateMachine Machine { get; } = TaskStateMachine.Load(Embedded("Erp.Hrm.Infrastructure.Access.task-status-model.json"));

    /// <summary>The moves a person asks for with a reason and a comment; the others (assign, start, submit, review, jobs) carry neither.</summary>
    public static IReadOnlyList<string> TextActions { get; } = [TaskActions.Cancel, TaskActions.Hold, TaskActions.Resume, TaskActions.Close, TaskActions.Reopen, TaskActions.Acknowledge, TaskActions.Rework];

    /// <summary>
    /// The model with the customer's tightening applied (FR-KRN-MET-30): switched-off moves are gone and the asked texts are compulsory. Moves made by
    /// the system or by a review cannot be switched off, so the review and the jobs keep reading <see cref="Machine"/>.
    /// </summary>
    public static TaskStateMachine Adjusted(IReadOnlyList<StatusModelRule> rules) => rules.Count == 0 ? Machine : Machine.Adjusted(
        [.. rules.Where(r => r.Removed).Select(r => (r.Action, r.From))],
        [.. rules.Where(r => r.ReasonRequired).Select(r => (r.Action, r.From))],
        [.. rules.Where(r => r.CommentRequired).Select(r => (r.Action, r.From))]);

    /// <summary>A transition the system or a review makes: nobody may switch it off.</summary>
    public static bool IsFixed(TaskTransition t) => t.Actors.All(a => a is TaskActors.Reviewer or TaskActors.System) || t.Actors.Contains(TaskActors.System) || t.Action == TaskActions.Assign;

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
            Id = id ?? TaskIds.Next(now),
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

/// <summary>
/// Time-ordered ids for a task's history (UUIDv7 whose 12 bits after the time count up within one millisecond of this process), so rows written in the same millisecond
/// (one transaction, or a test clock that stands still) keep the order they were written in: the history is read by capture time, then by id.
/// </summary>
internal static class TaskIds
{
    private static readonly object Gate = new();
    private static long _lastMs = -1;
    private static int _counter;

    public static Guid Next(DateTimeOffset now)
    {
        long ms;
        int counter;
        lock (Gate)
        {
            ms = Math.Max(now.ToUnixTimeMilliseconds(), _lastMs);
            if (ms == _lastMs)
            {
                _counter++;
                if (_counter > 0xFFF)
                {
                    ms++;
                    _counter = 0;
                }
            }
            else
            {
                _counter = 0;
            }

            _lastMs = ms;
            counter = _counter;
        }

        Span<byte> b = stackalloc byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        b[0] = (byte)(ms >> 40);
        b[1] = (byte)(ms >> 32);
        b[2] = (byte)(ms >> 24);
        b[3] = (byte)(ms >> 16);
        b[4] = (byte)(ms >> 8);
        b[5] = (byte)ms;
        b[6] = (byte)(0x70 | ((counter >> 8) & 0x0F));
        b[7] = (byte)counter;
        b[8] = (byte)(0x80 | (b[8] & 0x3F));
        return new Guid(b, bigEndian: true);
    }
}

/// <summary>The task status model as the customer's status model screen and API show it (FR-KRN-MET-30).</summary>
internal sealed class TaskStatusModelSource : IStatusModelSource
{
    public StatusModelDefinition Model { get; } = new("hrm.task", "hrm", new Dictionary<string, string> { ["en"] = "Field task", ["ur"] = "فیلڈ کا کام" },
        TaskModel.Machine.Statuses, TaskStatuses.Closed,
        [.. TaskModel.Machine.Transitions.SelectMany(t => t.From.Select(f => new StatusTransition(t.Action, f, t.To, TaskModel.IsFixed(t), TaskModel.TextActions.Contains(t.Action),
            t.Reason == TaskTextRule.Required, t.Comment == TaskTextRule.Required)))]);
}
