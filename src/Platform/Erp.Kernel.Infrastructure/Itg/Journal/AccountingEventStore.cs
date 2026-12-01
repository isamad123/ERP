using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Journal;

/// <summary>
/// The kernel posting stub (D-43, slice S1.45): writes <c>itg.accounting_events</c>, append-only and balanced by construction. The facts are kept as
/// <c>{reference, reverses?, facts: [{kind, key, allocation, project, amount, memo}]}</c>: never an account (the customer's mapping is applied when the journal is built),
/// never an employee. The same source raised again with the same facts changes nothing; with other facts it is the next version, which supersedes the latest.
/// </summary>
public sealed class AccountingEventStore(ITenantConnectionProvider tenant, IClock clock) : IAccountingEvents
{
    public async Task<AccountingEventResult> RaiseAsync(AccountingEventRequest request, DbConnection? connection, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (connection is not null && transaction is not null)
        {
            return await RaiseAsync(request, null, (NpgsqlConnection)connection, (NpgsqlTransaction)transaction, cancellationToken).ConfigureAwait(false);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await RaiseAsync(request, null, c, tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Raises the event; <paramref name="reverses"/> names the reference a reversal reverses.</summary>
    internal async Task<AccountingEventResult> RaiseAsync(AccountingEventRequest request, string? reverses, NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.SourceModule) || string.IsNullOrWhiteSpace(request.SourceType) || string.IsNullOrWhiteSpace(request.Reference) || request.CurrencyCode.Length != 3)
        {
            throw new JournalException("errors.journal.event_invalid");
        }

        var facts = request.Facts.Select(f => f with { Amount = decimal.Round(f.Amount, JournalRules.Scale, MidpointRounding.ToEven) }).Where(f => f.Amount != 0m).ToList();
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtextextended($1, 0))", ct, $"acc:{request.CompanyId}:{request.SourceModule}:{request.SourceId}").ConfigureAwait(false);
        Guid? latestId = null;
        var version = 0;
        string? latestLines = null;
        await using (var q = IdentityDb.Command(c, tx, """
            select id, posting_version, lines::text from itg.accounting_events
            where company_id = $1 and source_module = $2 and source_id = $3 order by posting_version desc limit 1
            """, request.CompanyId, request.SourceModule, request.SourceId))
        await using (var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                latestId = r.GetGuid(0);
                version = r.GetInt32(1);
                latestLines = r.GetString(2);
            }
        }

        var document = Document(request.Reference, reverses, facts);
        if (latestId is null && facts.Count == 0)
        {
            return new AccountingEventResult(Guid.Empty, 0, false);
        }

        if (latestId is not null && Same(latestLines!, document))
        {
            return new AccountingEventResult(latestId.Value, version, false);
        }

        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var total = JournalRules.EventTotal(facts);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.accounting_events (id, company_id, source_module, source_type, source_id, posting_version, event_date, currency_code, lines, total_debit, total_credit, supersedes_event_id, created_at, created_by)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $10, $11, $12, $13)
            """, ct, id, request.CompanyId, request.SourceModule, request.SourceType, request.SourceId, version + 1, request.EventDate, request.CurrencyCode,
            new JsonPayload(document.ToJsonString()), total, latestId, now, request.ActorId).ConfigureAwait(false);
        return new AccountingEventResult(id, version + 1, true);
    }

    internal static JsonObject Document(string reference, string? reverses, IReadOnlyList<JournalFact> facts)
    {
        var array = new JsonArray();
        foreach (var f in facts)
        {
            array.Add(new JsonObject
            {
                ["kind"] = f.Kind,
                ["key"] = f.Key,
                ["allocation"] = f.Allocation,
                ["project"] = f.Project,
                ["amount"] = f.Amount.ToString("0.0000", CultureInfo.InvariantCulture),
                ["memo"] = f.Memo,
            });
        }

        var doc = new JsonObject { ["reference"] = reference };
        if (reverses is not null)
        {
            doc["reverses"] = reverses;
        }

        doc["facts"] = array;
        return doc;
    }

    private static bool Same(string stored, JsonObject document) => JsonNode.DeepEquals(JsonNode.Parse(stored), document);

    /// <summary>The facts, reference and reversed reference of a stored event.</summary>
    internal static (string Reference, string? Reverses, IReadOnlyList<JournalFact> Facts) Read(string lines)
    {
        using var doc = JsonDocument.Parse(lines);
        var root = doc.RootElement;
        var reference = root.GetProperty("reference").GetString() ?? string.Empty;
        var reverses = root.TryGetProperty("reverses", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString() : null;
        var facts = new List<JournalFact>();
        foreach (var f in root.GetProperty("facts").EnumerateArray())
        {
            string? Text(string name) => f.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            facts.Add(new JournalFact(Text("kind")!, Text("key")!, Text("allocation"), Text("project"), decimal.Parse(Text("amount")!, CultureInfo.InvariantCulture), Text("memo")));
        }

        return (reference, reverses, facts);
    }
}
