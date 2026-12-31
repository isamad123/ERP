using System.Data.Common;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Workflow;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// The kernel contract <see cref="IRequestErasure"/> (X3, R-3346). Which values are a person's is the document type's own declaration (<c>class</c> in <c>workflow.json</c>, or the class the customer
/// gave the stored field it repeats), so a new field of a type needs nothing here. The history of a request accepts it only under the transaction setting <c>erp.person_erasure</c> and only as taking
/// values out (rule <c>wf.tg_workflow_history_erasure</c>). The change log says that values were erased, never what they were.
/// </summary>
internal sealed class RequestErasure(WorkflowCatalog catalog, IClock clock, IAuditContext audit) : IRequestErasure
{
    private static readonly string[] Classes = ["personal", "restricted"];

    public async Task<int> EraseAsync(IReadOnlyCollection<Guid> documentIds, IReadOnlyCollection<Guid> heldSubjectIds, Guid actorId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        ArgumentNullException.ThrowIfNull(heldSubjectIds);
        if (transaction is not NpgsqlTransaction { Connection: { } c } tx)
        {
            throw new ArgumentException("The caller's open transaction is needed.", nameof(transaction));
        }

        var ct = cancellationToken;
        var now = clock.UtcNow;
        var entries = new List<ChangeEntry>();
        void Log(string table, Guid id, string field) => entries.Add(new ChangeEntry(Guid.CreateVersion7(now), now, actorId, audit.ActorKind, table, id, null, "update",
            [new JsonObject { ["field"] = field, ["after"] = "erased" }, new JsonObject { ["field"] = "privacy_erasure", ["after"] = "anonymised" }], null, audit.CorrelationId, audit.IpAddress, audit.Source, actorId));

        await IdentityDb.ExecuteAsync(c, tx, "select set_config('erp.person_erasure', 'on', true)", ct).ConfigureAwait(false);
        var changed = 0;
        if (documentIds.Count > 0)
        {
            var documents = documentIds.Distinct().ToArray();
            var types = await ReadAsync(c, tx, "select distinct document_type from wf.workflow_instances where document_id = any($1)", r => r.GetString(0), ct, documents).ConfigureAwait(false);
            foreach (var type in types)
            {
                var own = catalog.Find(type) is not { } known ? [] : known.Fields.Where(f => Classes.Contains(WorkflowCatalog.ClassOf(f), StringComparer.Ordinal)).Select(f => f.Name).ToArray();
                if (own.Length == 0)
                {
                    continue;
                }

                foreach (var id in await ReadAsync(c, tx, """
                    update wf.workflow_instances
                    set context = jsonb_set(context, '{values}', (context -> 'values') - $3::text[]), route_values = route_values - $3::text[], updated_at = $4, updated_by = $5, row_version = row_version + 1
                    where document_type = $1 and document_id = any($2) and (coalesce(context -> 'values', '{}'::jsonb) ?| $3::text[] or coalesce(route_values, '{}'::jsonb) ?| $3::text[])
                    returning id
                    """, r => r.GetGuid(0), ct, type, documents, own, now, actorId).ConfigureAwait(false))
                {
                    Log("wf.workflow_instances", id, "context");
                    changed++;
                }

                changed += await IdentityDb.ExecuteAsync(c, tx, """
                    update wf.workflow_history h
                    set details = jsonb_set(h.details, '{values}', (h.details -> 'values') - $3::text[]) || '{"erased": true}'::jsonb
                    from wf.workflow_instances i
                    where i.id = h.instance_id and i.document_type = $1 and i.document_id = any($2) and coalesce(h.details -> 'values', '{}'::jsonb) ?| $3::text[]
                    """, ct, type, documents, own).ConfigureAwait(false);
            }
        }

        if (heldSubjectIds.Count > 0)
        {
            foreach (var id in await ReadAsync(c, tx, """
                update iam.maker_checker_requests
                set payload = '{"erased": true}'::jsonb, reason = null, status = case when status = 'pending' then 'expired' else status end, updated_at = $2, updated_by = $3, row_version = row_version + 1
                where subject_id = any($1) and (not (payload ? 'erased') or reason is not null)
                returning id
                """, r => r.GetGuid(0), ct, heldSubjectIds.Distinct().ToArray(), now, actorId).ConfigureAwait(false))
            {
                Log("iam.maker_checker_requests", id, "payload");
                changed++;
            }
        }

        if (entries.Count > 0)
        {
            await AuditDb.AppendChangesAsync(c, tx, entries, ct).ConfigureAwait(false);
        }

        return changed;
    }

    private static Task<List<T>> ReadAsync<T>(NpgsqlConnection c, NpgsqlTransaction tx, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params object[] args) =>
        Notifications.NotificationConsumer.ReadAsync(c, tx, sql, map, ct, args);
}
