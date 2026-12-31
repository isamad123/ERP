using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Audit;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Domain.Generated.Aud;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// Search, record history, access log, security events and export of the audit log (FR-KRN-AUD-04, FR-KRN-AUD-07,
/// FR-KRN-AUD-02, ADM-USR-04; slice S1.07 build item 6). Values pass through the field security of the record's table for
/// the viewer: hidden fields lose their values, masked ones are masked (a line manager sees no salary before or after).
/// Showing salary, personal or restricted values unmasked, and every export, writes one access-log row (ruling Q6).
/// </summary>
public sealed class AuditQueryService(
    KernelDbContext db,
    IServiceProvider services,
    ResourceCatalog resources,
    IDataScopeFilter scopes,
    IFieldAccess fields,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IFieldEncryptorProvider encryptors,
    ITenantConnectionProvider tenant,
    IAuditContext audit,
    IClock clock) : IAuditQueryService
{
    /// <summary>The change log as a data-scoped resource: permission <c>aud.changes.view</c>, located by company.</summary>
    public static ScopeTarget<ChangeLog> ChangesScope { get; } = new(
        "aud.changes",
        new Dictionary<ScopeDimension, Expression<Func<ChangeLog, Guid?>>> { [ScopeDimension.Company] = e => e.CompanyId },
        new Dictionary<string, Expression<Func<ChangeLog, string?>>>());

    private static readonly string[] SignInEvents = ["iam.sign_in_succeeded", "iam.sign_in_failed"];

    public async Task<AuditPage<ChangeItem>> ChangesAsync(ChangeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 1, AuditLimits.MaxPage);
        var rows = await ChangeRowsAsync(query, limit + 1, cancellationToken).ConfigureAwait(false);
        var page = rows.Take(limit).ToList();
        var (items, shown) = await PresentAsync(page, recordAccess: null, cancellationToken).ConfigureAwait(false);
        await LogShownAsync("aud.change_log", null, shown, "view", items.Count, cancellationToken).ConfigureAwait(false);
        return new AuditPage<ChangeItem>(items, rows.Count > limit ? Cursor(page[^1].OccurredAt, page[^1].Id) : null);
    }

    public async Task<AuditExport> ExportChangesAsync(ChangeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var rows = await ChangeRowsAsync(query with { Cursor = null }, AuditLimits.ExportRows + 1, cancellationToken).ConfigureAwait(false);
        var truncated = rows.Count > AuditLimits.ExportRows;
        var (items, shown) = await PresentAsync(rows.Take(AuditLimits.ExportRows).ToList(), recordAccess: null, cancellationToken).ConfigureAwait(false);
        var csv = new StringBuilder("occurred_at,actor_user_id,actor_kind,entity_type,entity_id,company_id,action,source,correlation_id,ip_address,changes\r\n");
        foreach (var i in items)
        {
            csv.AppendJoin(',', [
                i.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture), Csv(i.ActorUserId?.ToString()), i.ActorKind,
                Csv(i.EntityType), i.EntityId.ToString(), Csv(i.CompanyId?.ToString()), i.Action, Csv(i.Source), Csv(i.CorrelationId?.ToString()), Csv(i.IpAddress), Csv(i.Changes.ToJsonString())]);
            csv.Append("\r\n");
        }

        // Every export is logged, whatever it contains (build item 6).
        await LogShownAsync("aud.change_log", null, ["changes", .. shown], "export", items.Count, cancellationToken, always: true).ConfigureAwait(false);
        return new AuditExport(csv.ToString(), items.Count, truncated);
    }

    public async Task<IReadOnlyList<ChangeItem>?> HistoryAsync(string entityType, Guid entityId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        FieldAccessMap? recordAccess = null;
        if (resources.Find(entityType) is { } resource)
        {
            // The viewer must be able to read the record itself: permission, data scope, and its field security (Q10).
            if (resource.ReadAccess is null || !await permissions.HasPermissionAsync(entityType + ".read", cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            recordAccess = await resource.ReadAccess(services, entityId, cancellationToken).ConfigureAwait(false);
            if (recordAccess is null)
            {
                return null;
            }
        }
        else if (!await permissions.HasPermissionAsync(AuditPermissions.ViewChanges, cancellationToken).ConfigureAwait(false))
        {
            // Tables without their own read API (and event-only entities) are for auditors only.
            return null;
        }

        if ((await HiddenTypesAsync(cancellationToken).ConfigureAwait(false)).Contains(entityType) || (await OwnMattersAsync(cancellationToken).ConfigureAwait(false)).Contains(entityId)
            || (entityType == "doc.files" && await KeptFileAsync(entityId, cancellationToken).ConfigureAwait(false)))
        {
            return null; // review S1.72 M8: a restricted record's history is for its designated readers only
        }

        if ((await RefusedRecordsAsync(entityType, [entityId], cancellationToken).ConfigureAwait(false)).Contains(entityId))
        {
            // The record's own role list decides (ruling R-1718): no values, and the access log keeps that the record was asked for.
            await LogShownAsync(entityType, entityId, [], "view", 0, cancellationToken, always: true).ConfigureAwait(false);
            return null;
        }

        var rows = await db.Set<ChangeLog>().AsNoTracking()
            .Where(e => e.EntityType == entityType && e.EntityId == entityId)
            .OrderByDescending(e => e.OccurredAt).Take(AuditLimits.ExportRows)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var company in rows.Select(r => r.CompanyId).OfType<Guid>().Distinct().ToList())
        {
            if (!await caller.CoversCompanyAsync(AuditPermissions.ViewHistory, company, cancellationToken).ConfigureAwait(false))
            {
                rows = [.. rows.Where(r => r.CompanyId != company)]; // the right to read histories, for the company of the change
                if (rows.Count == 0)
                {
                    return null;
                }
            }
        }

        var (items, shown) = await PresentAsync(rows, recordAccess, cancellationToken).ConfigureAwait(false);
        await LogShownAsync(entityType, entityId, shown, "view", items.Count, cancellationToken).ConfigureAwait(false);
        return items;
    }

    public async Task<AuditPage<AccessLogItem>> AccessLogAsync(AccessLogQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 1, AuditLimits.MaxPage);
        var hidden = await HiddenTypesAsync(cancellationToken).ConfigureAwait(false);
        var own = await OwnMattersAsync(cancellationToken).ConfigureAwait(false);
        var q = db.Set<AccessLog>().AsNoTracking().Where(e => !hidden.Contains(e.EntityType) && (e.EntityId == null || !own.Contains(e.EntityId.Value))
            && (e.EntityType != "doc.files" || !db.Set<Domain.Generated.Doc.File>().Any(f => f.Id == e.EntityId && (hidden.Contains(f.OwnerType) || own.Contains(f.OwnerId)))));
        if (query.UserId is { } user)
        {
            q = q.Where(e => e.ActorUserId == user);
        }

        if (query.EntityType is { } type)
        {
            q = q.Where(e => e.EntityType == type);
        }

        if (query.EntityId is { } id)
        {
            q = q.Where(e => e.EntityId == id);
        }

        q = Between(q, query.From, query.To);
        if (ParseCursor(query.Cursor) is var (at, after))
        {
            q = q.Where(e => e.OccurredAt < at || (e.OccurredAt == at && e.Id.CompareTo(after) < 0));
        }

        var rows = await q.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var lookers = await LookersAsync(connection, rows.Select(r => r.ActorUserId), cancellationToken).ConfigureAwait(false);
        var page = rows.Take(limit).Select(e => new AccessLogItem(e.Id, e.OccurredAt, e.ActorUserId, e.EntityType, e.EntityId, e.Fields, e.Action, e.RowCount, e.CorrelationId,
            lookers.GetValueOrDefault(e.ActorUserId).Name, lookers.GetValueOrDefault(e.ActorUserId).Kind ?? LookActors.Unknown)).ToList();
        return new AuditPage<AccessLogItem>(page, rows.Count > limit ? Cursor(page[^1].OccurredAt, page[^1].Id) : null);
    }

    public Task<AuditPage<SecurityEventItem>> SecurityEventsAsync(SecurityEventQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var q = db.Set<SecurityEvent>().AsNoTracking();
        if (query.EventType is { } type)
        {
            q = q.Where(e => e.EventType == type);
        }

        if (query.Severity is { } severity)
        {
            q = q.Where(e => e.Severity == severity);
        }

        if (query.Actor is { } actor)
        {
            q = q.Where(e => e.Actor == actor);
        }

        if (query.Subject is { } subject)
        {
            q = q.Where(e => e.Subject == subject);
        }

        return EventPageAsync(q, query.From, query.To, query.Cursor, query.Limit, cancellationToken);
    }

    public async Task<AuditPage<SecurityEventItem>> MySignInsAsync(string? cursor, int limit, CancellationToken cancellationToken)
    {
        var me = audit.ActorUserId ?? throw new AccessDeniedException();
        var user = await db.Set<Domain.Generated.Iam.User>().AsNoTracking().Where(u => u.Id == me).Select(u => new { u.Username, u.Email }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var logins = user is null ? [] : new[] { user.Username.Trim().ToLowerInvariant(), user.Email.Trim().ToLowerInvariant() };
        var id = me.ToString();
        var q = db.Set<SecurityEvent>().AsNoTracking().Where(e => SignInEvents.Contains(e.EventType) && (e.Actor == id || (e.Subject != null && logins.Contains(e.Subject))));
        return await EventPageAsync(q, null, null, cursor, limit, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<AuditPage<SecurityEventItem>> EventPageAsync(IQueryable<SecurityEvent> q, DateTimeOffset? from, DateTimeOffset? to, string? cursor, int limit, CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, AuditLimits.MaxPage);
        if (from is { } f)
        {
            q = q.Where(e => e.OccurredAt >= f);
        }

        if (to is { } t)
        {
            q = q.Where(e => e.OccurredAt < t);
        }

        if (ParseCursor(cursor) is var (at, after))
        {
            q = q.Where(e => e.OccurredAt < at || (e.OccurredAt == at && e.Id.CompareTo(after) < 0));
        }

        var rows = await q.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var page = rows.Take(limit).Select(e => new SecurityEventItem(e.Id, e.OccurredAt, e.EventType, e.Actor, e.Subject, e.Severity, JsonNode.Parse(e.Details.RootElement.GetRawText()) as JsonObject ?? [])).ToList();
        return new AuditPage<SecurityEventItem>(page, rows.Count > limit ? Cursor(page[^1].OccurredAt, page[^1].Id) : null);
    }

    /// <summary>The entity types a module restricts to a permission the caller does not hold (<see cref="IRestrictedAuditEntities"/>, review S1.72 M8).</summary>
    private async Task<string[]> HiddenTypesAsync(CancellationToken cancellationToken)
    {
        var hidden = new List<string>();
        foreach (var rule in services.GetServices<IRestrictedAuditEntities>())
        {
            if (!await permissions.HasPermissionAsync(rule.Permission, cancellationToken).ConfigureAwait(false))
            {
                hidden.AddRange(rule.EntityTypes);
            }
        }

        return [.. hidden.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>A file of a record whose entries the caller does not find: its own entries are left out too.</summary>
    private async Task<bool> KeptFileAsync(Guid id, CancellationToken cancellationToken)
    {
        var hidden = await HiddenTypesAsync(cancellationToken).ConfigureAwait(false);
        var own = await OwnMattersAsync(cancellationToken).ConfigureAwait(false);
        return await db.Set<Domain.Generated.Doc.File>().AnyAsync(f => f.Id == id && (hidden.Contains(f.OwnerType) || own.Contains(f.OwnerId)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The records of matters that concern the caller: no entry of them is listed to that person (<see cref="IOwnMatterAuditEntities"/>, R-3775).</summary>
    private async Task<Guid[]> OwnMattersAsync(CancellationToken cancellationToken)
    {
        var own = new HashSet<Guid>();
        foreach (var rule in services.GetServices<IOwnMatterAuditEntities>())
        {
            own.UnionWith(await rule.OwnMattersAsync(cancellationToken).ConfigureAwait(false));
        }

        return [.. own];
    }

    /// <summary>The events of the cases, by code: an entry about one never lists a person.</summary>
    private static readonly string[] CaseNotices =
    [
        .. new[] { "attention", "deadline_passed", "attention_sensitive", "deadline_passed_sensitive" }
            .Select(e => $$"""[{"field": "event_code", "after": "{{Notifications.ConfidentialMessages.CaseEvents}}{{e}}"}]"""),
    ];

    private async Task<List<ChangeLog>> ChangeRowsAsync(ChangeQuery query, int take, CancellationToken cancellationToken)
    {
        var hidden = await HiddenTypesAsync(cancellationToken).ConfigureAwait(false);
        var own = await OwnMattersAsync(cancellationToken).ConfigureAwait(false);
        // Read beside the model: its filter leaves these messages out, and lifting it here would lift the filters of the requests below too.
        var marked = db.Database.SqlQuery<Guid>($"""select m.id as "Value" from ntf.outbound_messages m where m.payload @> {Notifications.ConfidentialMessages.Mark}::jsonb""");
        // An entry about a request or a task is listed when the plain lists of the engine would answer the row (ConfidentialRequests).
        var listed = db.Set<ChangeLog>().AsNoTracking().Where(e => !hidden.Contains(e.EntityType) && !own.Contains(e.EntityId)
            && (e.EntityType != "doc.files" || !db.Set<Domain.Generated.Doc.File>().Any(f => f.Id == e.EntityId && (hidden.Contains(f.OwnerType) || own.Contains(f.OwnerId))))
            && (e.EntityType != "wf.workflow_instances" || db.Set<Domain.Generated.Wf.WorkflowInstance>().Any(i => i.Id == e.EntityId))
            && (e.EntityType != "wf.workflow_tasks" || db.Set<Domain.Generated.Wf.WorkflowTask>().Any(t => t.Id == e.EntityId))
            // The delivery result of a confidential notice names nobody (X2, R-3341), whatever the age of the entry: by the events of the cases and by the mark of the message itself (R-3779).
            && (e.EntityType != "ntf.outbound_messages" || !EF.Functions.JsonContains(e.Changes, """[{"field": "user_id"}]""")
                || (!CaseNotices.Any(n => EF.Functions.JsonContains(e.Changes, n))
                    && !marked.Any(m => m == e.EntityId))));
        var q = await scopes.ApplyAsync(listed, ChangesScope, "view",
            new BuildingBlocks.Infrastructure.Persistence.DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        if (query.UserId is { } user)
        {
            q = q.Where(e => e.ActorUserId == user);
        }

        if (query.EntityType is { } type)
        {
            q = q.Where(e => e.EntityType == type);
        }

        if (query.EntityId is { } id)
        {
            q = q.Where(e => e.EntityId == id);
        }

        if (query.Action is { } action)
        {
            q = q.Where(e => e.Action == action);
        }

        if (query.Source is { } source)
        {
            q = q.Where(e => e.Source == source);
        }

        q = Between(q, query.From, query.To);
        if (ParseCursor(query.Cursor) is var (at, _))
        {
            q = q.Where(e => e.OccurredAt < at); // occurred_at is strictly increasing along the chain (P2)
        }

        return await q.OrderByDescending(e => e.OccurredAt).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IQueryable<T> Between<T>(IQueryable<T> q, DateTimeOffset? from, DateTimeOffset? to)
        where T : class
    {
        if (from is { } f)
        {
            q = q.Where(e => EF.Property<DateTimeOffset>(e, "OccurredAt") >= f);
        }

        if (to is { } t)
        {
            q = q.Where(e => EF.Property<DateTimeOffset>(e, "OccurredAt") < t);
        }

        return q;
    }

    /// <summary>Decrypts protected values and applies the viewer's field security; returns the sensitive fields shown.</summary>
    private async Task<(List<ChangeItem> Items, List<string> Shown)> PresentAsync(List<ChangeLog> rows, FieldAccessMap? recordAccess, CancellationToken cancellationToken)
    {
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var items = new List<ChangeItem>(rows.Count);
        if (rows.Count == 0)
        {
            return (items, []);
        }

        var key = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var reader = new AuditValueReader(connection, key);
        var maps = new Dictionary<(string, Guid?), FieldAccessMap?>();
        var actorNames = await ActorNamesAsync(connection, rows.Select(r => r.ActorUserId), cancellationToken).ConfigureAwait(false);
        var withheld = new Dictionary<string, IReadOnlySet<Guid>>(StringComparer.Ordinal);
        foreach (var type in rows.Select(r => r.EntityType).Distinct(StringComparer.Ordinal))
        {
            withheld[type] = await RefusedRecordsAsync(type, [.. rows.Where(r => r.EntityType == type).Select(r => r.EntityId).Distinct()], cancellationToken).ConfigureAwait(false);
        }

        var untold = await UntoldAsync(withheld, cancellationToken).ConfigureAwait(false);
        var tables = services.GetService<AuditCatalog>();
        foreach (var row in rows.Where(r => !untold.Contains((r.EntityType, r.EntityId))))
        {
            var resource = resources.Find(row.EntityType);
            FieldAccessMap? map = null;
            if (resource is not null)
            {
                if (recordAccess is not null)
                {
                    map = recordAccess;
                }
                else if (!maps.TryGetValue((row.EntityType, row.CompanyId), out map))
                {
                    // A search across records (review S1.07 finding 1): only roles that see every record of the company count,
                    // so a role that opens a field on its own rows only (the Employee's own salary) does not open it here.
                    map = await fields.ForEveryRowAsync(resource.Fields, resource.IsScoped, "read", row.CompanyId, cancellationToken).ConfigureAwait(false);
                    maps[(row.EntityType, row.CompanyId)] = map;
                }
            }

            var changes = new JsonArray();
            foreach (var stored in (JsonNode.Parse(row.Changes.RootElement.GetRawText()) as JsonArray ?? []).OfType<JsonObject>())
            {
                var field = (string?)stored["field"] ?? string.Empty;
                var known = resource?.Fields.Find(field);
                // A classed value whose field security cannot be decided here (a table without its own API, or a field the
                // catalogue does not know) stays hidden (review S1.07 finding 4); unclassed values of such entries are shown.
                // What only a view of its own may show (api_withheld, R-2625) is not shown here either; the log itself keeps it.
                if (withheld[row.EntityType].Contains(row.EntityId) || tables?.Find(row.EntityType)?.Withheld?.Contains(field) == true)
                {
                    changes.Add(new JsonObject { ["field"] = field, ["hidden"] = true });
                    continue;
                }

                var level = known is null || map is null
                    ? stored["class"] is null ? FieldAccessLevel.ReadOnly : FieldAccessLevel.Hidden
                    : map.Of(field);
                if (level == FieldAccessLevel.Hidden)
                {
                    changes.Add(new JsonObject { ["field"] = field, ["hidden"] = true });
                    continue;
                }

                var change = await reader.ReadAsync(row.EntityType, stored, row.SubjectPersonId, cancellationToken).ConfigureAwait(false);
                if (known is { IsCustom: true } && map is not null)
                {
                    // Each custom field follows its own rule (FR-KRN-MET-02; review S1.07 finding 3).
                    foreach (var side in new[] { "before", "after" })
                    {
                        if (change[side] is JsonObject custom)
                        {
                            FieldShaping.ShapeCustom(custom, map);
                        }
                    }
                }

                if (level == FieldAccessLevel.Masked)
                {
                    foreach (var side in new[] { "before", "after" })
                    {
                        if (change.ContainsKey(side))
                        {
                            change[side] = FieldShaping.Mask(change[side]);
                        }
                    }
                }
                else if (stored["class"] is not null && change["erased"] is null && (change.ContainsKey("before") || change.ContainsKey("after")))
                {
                    shown.Add(row.EntityType + "." + field);
                }

                changes.Add(change);
            }

            items.Add(new ChangeItem(row.Id, row.OccurredAt, row.ActorUserId, row.ActorKind, row.EntityType, row.EntityId, row.CompanyId, row.Action, row.Source,
                row.CorrelationId, row.IpAddress?.ToString(), changes,
                row.ActorUserId is { } actorId && actorNames.TryGetValue(actorId, out var actorName) ? actorName : null));
        }

        // A search that touched a restricted record says so in the access log, without any value (ruling R-1718).
        foreach (var (type, ids) in withheld)
        {
            var hidden = rows.Count(r => r.EntityType == type && ids.Contains(r.EntityId) && !untold.Contains((r.EntityType, r.EntityId)));
            if (hidden > 0)
            {
                await LogShownAsync(type, null, [], "view", hidden, cancellationToken, always: true).ConfigureAwait(false);
            }
        }

        return (items, [.. shown]);
    }

    /// <summary>Records whose existence the caller is not told (<see cref="IRecordValueGate.UntoldAsync"/>), among those whose values are refused.</summary>
    private async Task<HashSet<(string Type, Guid Id)>> UntoldAsync(Dictionary<string, IReadOnlySet<Guid>> withheld, CancellationToken cancellationToken)
    {
        var untold = new HashSet<(string, Guid)>();
        foreach (var gate in services.GetServices<IRecordValueGate>().Where(g => withheld.GetValueOrDefault(g.EntityType)?.Count > 0))
        {
            untold.UnionWith((await gate.UntoldAsync([.. withheld[gate.EntityType]], cancellationToken).ConfigureAwait(false)).Select(id => (gate.EntityType, id)));
        }

        return untold;
    }

    private async Task<IReadOnlySet<Guid>> RefusedRecordsAsync(string entityType, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var refused = new HashSet<Guid>();
        foreach (var gate in services.GetServices<IRecordValueGate>().Where(g => g.EntityType == entityType))
        {
            refused.UnionWith(await gate.RefusedAsync(ids, cancellationToken).ConfigureAwait(false));
        }

        return refused;
    }

    /// <summary>Display names of the people who made the changes (S1.12c: "who" in the record-history panel) or looked (S1.98).</summary>
    private static async Task<Dictionary<Guid, string>> ActorNamesAsync(NpgsqlConnection connection, IEnumerable<Guid?> actors, CancellationToken cancellationToken)
    {
        var ids = actors.OfType<Guid>().Distinct().ToArray();
        var names = new Dictionary<Guid, string>();
        if (ids.Length == 0)
        {
            return names;
        }

        await using var command = new NpgsqlCommand("select id, display_name from iam.users where id = any($1) and not is_system", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        await using var result = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await result.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names[result.GetGuid(0)] = result.GetString(1);
        }

        return names;
    }

    /// <summary>Who stands behind a look: a user, the system, the vendor's support person (the number of the grant is the actor) or a connected system (review S1.98 M1, R-3020).</summary>
    private static async Task<Dictionary<Guid, (string? Name, string? Kind)>> LookersAsync(NpgsqlConnection connection, IEnumerable<Guid> actors, CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, (string? Name, string? Kind)>();
        await using var command = new NpgsqlCommand("""
            select id, case when is_system then null else display_name end, case when is_system then $2 else $3 end from iam.users where id = any($1)
            union all select grant_ref, platform_user_name, $4 from iam.support_grant_mirrors where grant_ref = any($1)
            union all select id, name, $5 from iam.api_clients where id = any($1)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = actors.Distinct().ToArray() });
        foreach (var kind in new[] { LookActors.SystemItself, LookActors.User, LookActors.Support, LookActors.ApiClient })
        {
            command.Parameters.Add(new NpgsqlParameter { Value = kind });
        }

        await using var result = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await result.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            found[result.GetGuid(0)] = (result.IsDBNull(1) ? null : result.GetString(1), result.GetString(2));
        }

        return found;
    }

    private async Task LogShownAsync(string entityType, Guid? entityId, List<string> shown, string action, int rows, CancellationToken cancellationToken, bool always = false)
    {
        if (shown.Count == 0 && !always)
        {
            return;
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AuditDb.AppendAccessAsync(connection, audit.ActorUserId ?? BaselineSeed.SystemUserId, entityType, entityId, shown, action, rows, audit.CorrelationId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public static string Cursor(DateTimeOffset at, Guid id) =>
        ((at.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10).ToString(CultureInfo.InvariantCulture) + "~" + id.ToString("N");

    /// <summary>A cursor from <see cref="Cursor"/>; anything else is refused as an invalid filter.</summary>
    public static (DateTimeOffset At, Guid Id)? ParseCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return null;
        }

        var parts = cursor.Split('~');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var micros) || !Guid.TryParseExact(parts[1], "N", out var id))
        {
            throw new ArgumentException("errors.audit.filter_invalid");
        }

        return (DateTimeOffset.UnixEpoch.AddTicks(micros * 10), id);
    }

    private static string Csv(string? value) =>
        value is null ? string.Empty
        : value.IndexOfAny([',', '"', '\r', '\n']) < 0 && !value.StartsWith('=') && !value.StartsWith('+') && !value.StartsWith('-') && !value.StartsWith('@')
            ? value
            : "\"" + (value.StartsWith('=') || value.StartsWith('+') || value.StartsWith('-') || value.StartsWith('@') ? "'" : string.Empty) + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
