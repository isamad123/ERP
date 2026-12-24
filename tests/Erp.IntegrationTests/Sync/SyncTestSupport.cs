using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Sync;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.Sync;

/// <summary>
/// A test module for the mobile sync machinery (slice S1.61b: "no entity is registered here; a test source proves the mechanism"). Its manifest declares three
/// commands (an offline capture that may wait for review, a capture that needs the person employed at the capture time, an online-only request) and the entity
/// <c>test.notes</c> (last write wins on the title). A note is a row of <c>ntf.in_app_items</c> of the person (event <c>test.note</c>), written with its receipt in
/// one transaction; the sync source answers the person's notes with their body masked, so it must never leave the server.
/// </summary>
public static class SyncTestSupport
{
    public const string Capture = "test.note.create";
    public const string Hired = "test.note.hired";
    public const string Online = "test.note.online";
    public const string Entity = "test.notes";

    /// <summary>How long the slow command holds its transaction open.</summary>
    public const double SlowSeconds = 0.5;

    /// <summary>A real permission the capture command asks for (the access test grants it for a period).</summary>
    public const string Permission = "ntf.subscriptions.read";

    public const string Manifest = """
        {"module": "test",
         "commands": [
           {"code": "test.note.create", "kind": "capture", "offline": true, "review": true, "entity": "test.notes"},
           {"code": "test.note.hired", "kind": "capture", "offline": true, "requiresEmployment": true},
           {"code": "test.note.online", "kind": "request", "offline": false}],
         "entities": [{"code": "test.notes", "conflict": "last_write_wins", "fields": ["title"]}]}
        """;

    /// <summary>The source's extra scope key: a test changes it to see the phone told to start again.</summary>
    public static ConcurrentDictionary<Guid, string> ScopeKeys { get; } = new();

    public static void Register(IServiceCollection services)
    {
        services.AddMobileManifest("test", Manifest);
        services.AddScoped<IMobileSyncSource, NotesSource>();
    }

    public sealed record NoteBody(string? Title, string? Body);

    public sealed record NoteChange(string? Title, string? Body);

    /// <summary>Maps the test module's command endpoints (they are ordinary endpoints marked as mobile commands).</summary>
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/test/sync/notes", (NoteBody body, HttpContext http, IPermissionChecker p, IClientActions actions, ICurrentClientAction current, ITenantConnectionProvider db,
            IClock clock, CancellationToken ct) => CreateAsync(body, http, p, actions, current, db, clock, true, 0, ct)).WithMetadata(new MobileCommandMetadata(Capture));
        app.MapPost("/api/test/sync/hired-notes", (NoteBody body, HttpContext http, IPermissionChecker p, IClientActions actions, ICurrentClientAction current, ITenantConnectionProvider db,
            IClock clock, CancellationToken ct) => CreateAsync(body, http, p, actions, current, db, clock, false, 0, ct)).WithMetadata(new MobileCommandMetadata(Hired));
        app.MapPost("/api/test/sync/online-notes", (NoteBody body, HttpContext http, IPermissionChecker p, IClientActions actions, ICurrentClientAction current, ITenantConnectionProvider db,
            IClock clock, CancellationToken ct) => CreateAsync(body, http, p, actions, current, db, clock, false, 0, ct)).WithMetadata(new MobileCommandMetadata(Online));

        // A command that keeps its transaction open for a while (review S1.61b H1: a burst of these must not exhaust the customer's connection pool).
        app.MapPost("/api/test/sync/slow-notes", (NoteBody body, HttpContext http, IPermissionChecker p, IClientActions actions, ICurrentClientAction current, ITenantConnectionProvider db,
            IClock clock, CancellationToken ct) => CreateAsync(body, http, p, actions, current, db, clock, false, SlowSeconds, ct)).WithMetadata(new MobileCommandMetadata(Capture));
        app.MapPut("/api/test/sync/notes/{id:guid}", ChangeAsync).WithMetadata(new MobileCommandMetadata(Capture));
    }

    private static async Task<IResult> CreateAsync(NoteBody body, HttpContext http, IPermissionChecker permissions, IClientActions actions, ICurrentClientAction current, ITenantConnectionProvider db,
        IClock clock, bool needsPermission, double holdSeconds, CancellationToken ct)
    {
        if (needsPermission && !await permissions.HasPermissionAsync(Permission, ct))
        {
            return Results.Problem(statusCode: 403, title: "errors.access.forbidden");
        }

        var user = Guid.Parse(http.User.FindFirstValue("sub")!);
        await using var c = (NpgsqlConnection)await db.DataSource.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var id = Guid.CreateVersion7();
        await Exec(c, tx, """
            insert into ntf.in_app_items (id, user_id, event_code, title, body, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'test.note', $3, $4, $5, $2, $5, $2, 1)
            """, ct, id, user, body.Title ?? "note", body.Body ?? "secret body", clock.UtcNow); // stamped by the injected clock, as generated tables are
        if (holdSeconds > 0)
        {
            await Exec(c, tx, "select pg_sleep($1)", ct, holdSeconds);
        }

        var receipt = current.LateForReview
            ? await actions.RecordAsync(tx, new ClientActionResult(ClientActionOutcome.InReview, 202, id.ToString("D")), ct)
            : await actions.RecordAsync(tx, ClientActionResult.Accepted(id.ToString("D"), 201), ct);
        await tx.CommitAsync(ct);
        return Results.Json(receipt, ClientActionAnswers.Json, statusCode: current.LateForReview ? 202 : 201);
    }

    /// <summary>A change of a note under the entity's conflict rule: the phone names the version it read in If-Match.</summary>
    private static async Task<IResult> ChangeAsync(Guid id, NoteChange body, HttpContext http, IClientActions actions, ITenantConnectionProvider db, IClock clock, CancellationToken ct)
    {
        var user = Guid.Parse(http.User.FindFirstValue("sub")!);
        await using var c = (NpgsqlConnection)await db.DataSource.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using var read = new NpgsqlCommand("select row_version from ntf.in_app_items where id = $1 and user_id = $2 for update", c, tx);
        read.Parameters.Add(new NpgsqlParameter { Value = id });
        read.Parameters.Add(new NpgsqlParameter { Value = user });
        if (await read.ExecuteScalarAsync(ct) is not long version)
        {
            return Results.Problem(statusCode: 404, title: "errors.data.not_found");
        }

        var changed = new List<string>();
        if (body.Title is not null)
        {
            changed.Add("title");
        }

        if (body.Body is not null)
        {
            changed.Add("body");
        }

        var decision = actions.ResolveConflict(Entity, version, changed, null);
        if (!decision.Apply)
        {
            var conflict = await actions.RecordAsync(tx, new ClientActionResult(ClientActionOutcome.Conflict, 409, id.ToString("D"), SyncCodes.ConflictError), ct);
            await tx.CommitAsync(ct);
            return Results.Problem(statusCode: 409, title: SyncCodes.ConflictError, extensions: new Dictionary<string, object?> { ["receipt"] = conflict, ["fields"] = decision.ConflictingFields });
        }

        await Exec(c, tx, "update ntf.in_app_items set title = coalesce($2, title), body = coalesce($3, body), updated_at = $4, row_version = row_version + 1 where id = $1", ct,
            id, decision.Fields.Contains("title") ? body.Title : null, decision.Fields.Contains("body") ? body.Body : null, clock.UtcNow);
        var receipt = await actions.RecordAsync(tx, ClientActionResult.Accepted(id.ToString("D")), ct);
        await tx.CommitAsync(ct);
        return Results.Json(receipt, ClientActionAnswers.Json);
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);
        foreach (var v in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The person's notes in change order; the body is masked for everyone, so field security must keep it off the phone.</summary>
    public sealed class NotesSource(ITenantConnectionProvider db) : IMobileSyncSource
    {
        private static readonly FieldCatalog NoteCatalog = new(SyncTestSupport.Entity, [new FieldInfo("title", "Title", null), new FieldInfo("body", "Body", "personal")]);

        private static readonly FieldAccessMap NoteAccess = new(new Dictionary<string, FieldAccessLevel> { ["title"] = FieldAccessLevel.ReadOnly, ["body"] = FieldAccessLevel.Masked });

        public string Entity => SyncTestSupport.Entity;

        public string ReadPermission => Permission;

        public FieldCatalog Catalog => NoteCatalog;

        public IReadOnlyList<SyncColumn> Columns { get; } = [new SyncColumn("title", "title"), new SyncColumn("body", "body"), new SyncColumn("version")];

        public int? MaxPageSize => null;

        public Task<string> ScopeKeyAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult(ScopeKeys.GetValueOrDefault(userId, string.Empty));

        public async Task<IReadOnlyList<SyncSourceRow>> ReadAsync(SyncQuery query, CancellationToken cancellationToken)
        {
            await using var c = (NpgsqlConnection)await db.DataSource.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                select id, updated_at, title, body, row_version from ntf.in_app_items
                where user_id = $1 and event_code = 'test.note' and ($2::timestamptz is null or (updated_at, id) > ($2, $3))
                order by updated_at, id limit $4
                """, c);
            command.Parameters.Add(new NpgsqlParameter { Value = query.UserId });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)query.AfterChangedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = query.AfterId });
            command.Parameters.Add(new NpgsqlParameter { Value = query.Limit });
            var rows = new List<SyncSourceRow>();
            await using var r = await command.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                rows.Add(new SyncSourceRow(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(1), false, null,
                    new JsonObject { ["title"] = r.GetString(2), ["body"] = r.GetString(3), ["version"] = r.GetInt64(4), ["internal"] = "never sent" }, NoteAccess));
            }

            return rows;
        }
    }
}

/// <summary>The HR module's as-of reader for the tests: a person is employed from the day the test names (FR-HRM-OFF-04, "made before the person was hired").</summary>
public sealed class TestWorkforce : IWorkforceDirectory
{
    public static ConcurrentDictionary<Guid, DateOnly> HiredOn { get; } = new();

    public static void Register(IServiceCollection services)
    {
        services.RemoveAll<IWorkforceDirectory>();
        services.AddScoped<IWorkforceDirectory, TestWorkforce>();
    }

    public Task<WorkforcePosition> PositionOfUserAsync(Guid userId, DateOnly asOf, CancellationToken cancellationToken) =>
        Task.FromResult(HiredOn.TryGetValue(userId, out var hired) && asOf >= hired ? new WorkforcePosition([userId], [userId], []) : WorkforcePosition.None);

    public Task<IReadOnlyList<Guid>> DirectReportsAsync(IReadOnlyCollection<Guid> managerEmploymentIds, DateOnly asOf, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> InOrgUnitsAsync(IReadOnlyCollection<Guid> orgUnitIds, DateOnly asOf, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> InBranchesAsync(IReadOnlyCollection<Guid> branchIds, DateOnly asOf, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> InCompaniesAsync(IReadOnlyCollection<Guid> companyIds, CancellationToken cancellationToken) => Empty();

    public Task<IReadOnlyList<Guid>> PersonsOfAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken cancellationToken) => Empty();

    private static Task<IReadOnlyList<Guid>> Empty() => Task.FromResult<IReadOnlyList<Guid>>([]);
}

/// <summary>A push provider adapter that records what it is handed (FR-KRN-NTF-08 test double); a token starting <c>invalid-</c> is reported invalid.</summary>
public sealed class RecordingPushProvider : IPushProvider
{
    public const string ProviderCode = "test_push";

    public static ConcurrentQueue<PushMessage> Sent { get; } = new();

    public string Code => ProviderCode;

    public static void Register(IServiceCollection services) => services.AddSingleton<IPushProvider, RecordingPushProvider>();

    public Task<PushDelivery> SendAsync(PushMessage message, CancellationToken cancellationToken)
    {
        if (message.Token.StartsWith("boom-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The adapter failed."); // review S1.61b L3: one bad message must not stop the queue
        }

        Sent.Enqueue(message);
        return Task.FromResult(message.Token.StartsWith("invalid-", StringComparison.Ordinal) ? PushDelivery.InvalidToken : PushDelivery.Delivered);
    }
}

/// <summary>A provider with a limit per minute, an outage, or one call that stays open until the worker stops (review S1.76c H1 and L1). It counts on the test clock.</summary>
public sealed class TroubledPushProvider(IClock clock) : IPushProvider
{
    private readonly Lock _gate = new();
    private long _minute;
    private int _inMinute;

    public int? PerMinute { get; init; }

    public bool Down { get; set; }

    public bool HangsOnce { get; set; }

    public int Calls { get; private set; }

    public ConcurrentQueue<Guid?> Delivered { get; } = new();

    public string Code => RecordingPushProvider.ProviderCode;

    public async Task<PushDelivery> SendAsync(PushMessage message, CancellationToken cancellationToken)
    {
        bool hang;
        lock (_gate)
        {
            Calls++;
            if (Down)
            {
                return PushDelivery.Retry;
            }

            var minute = clock.UtcNow.ToUnixTimeSeconds() / 60;
            _inMinute = minute == _minute ? _inMinute + 1 : 1;
            _minute = minute;
            if (_inMinute > PerMinute)
            {
                return PushDelivery.Busy;
            }

            hang = HangsOnce;
            HangsOnce = false;
        }

        if (hang)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        Delivered.Enqueue(message.NotificationId);
        return PushDelivery.Delivered;
    }
}

/// <summary>
/// An attachment owner for the isolation probe of the uploads (slice S1.61b): the owning record is a user of the bound customer, and only that user may attach to it.
/// The record is read from the customer's own database, so another customer's id is not found.
/// </summary>
public sealed class UserFilesOwner(ITenantConnectionProvider db, Erp.BuildingBlocks.Application.Security.ICurrentActor actor) : Erp.Kernel.Contracts.Documents.IAttachmentOwner
{
    public const string Type = "test.user_files";

    public string OwnerType => Type;

    public async Task<Erp.Kernel.Contracts.Documents.AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        await using var c = (NpgsqlConnection)await db.DataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select (select id from org.companies where not is_deleted order by created_at limit 1) from iam.users where id = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        return await command.ExecuteScalarAsync(cancellationToken) is Guid company
            ? new Erp.Kernel.Contracts.Documents.AttachmentOwnerAccess(company, ownerId == actor.UserId, ownerId == actor.UserId, false)
            : null;
    }
}
