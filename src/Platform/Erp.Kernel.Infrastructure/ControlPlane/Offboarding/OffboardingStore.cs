using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <summary>A customer as their leaving sees them, read in one statement.</summary>
internal sealed record LeavingCustomer(Guid Id, string Code, string Name, string Status, string Country, bool LegalHold, Guid? DatabaseId, int? FilesHeld, DateTimeOffset? CountedAt, bool Busy, ClosingRow? Closing)
{
    /// <summary>The count of held files counts only when it was taken after the closing: before it the customer's people could still put files on hold.</summary>
    public int? HeldSinceClosing => Closing is { } c && CountedAt is { } at && at >= c.ClosedAt ? FilesHeld : null;

    public OffboardingFacts Facts(bool onPremises, int? keepDays) => new(onPremises, DatabaseId is not null, Closing?.Status == OffboardingStatuses.Cancelled ? null : Closing?.Status, Closing?.ClosedAt,
        Closing?.AgreedUntil, keepDays, LegalHold, Closing?.CopyState, HeldSinceClosing, Busy, Closing?.Repeats is not null);
}

internal sealed record ClosingRow(Guid Id, string Status, Guid CloseRequestId, DateTimeOffset ClosedAt, string Reason, string ContactName, string ContactEmail, DateOnly? AgreedUntil, DateTimeOffset? NoticeSentAt,
    string? CopyState, string? CopyVia, string? CopyBy, string? CopyStatement, DateTimeOffset? CopyAt, string? CopyManifest, Guid? DeleteRequestId, int? KeepDays, DateOnly? OutsideUntil, string? OutsideNote,
    DateTimeOffset? OutsideConfirmedAt, string? OutsideConfirmedBy, DateTimeOffset? StartedAt, string? StartedBy, string? Progress, string? ErrorCode, DateTimeOffset? DeletedAt, DateTimeOffset? CancelledAt,
    string? CertificateNo, string? Certificate, string? Signature, string? KeyId, string? Repeats, string StatusBefore);

/// <summary>What a deletion wrote down about itself (<c>progress</c>): what there was at its beginning, the steps done, the files of the backup folder nobody looked into and, when it stopped, where to look.</summary>
internal sealed record DeletionProgress(IReadOnlyDictionary<string, long> Found, IReadOnlyList<PlatformDeletionStep> Steps, IReadOnlyList<string> Places, IReadOnlyList<string> OtherFiles)
{
    public static readonly DeletionProgress None = new(new Dictionary<string, long>(), [], [], []);

    public static DeletionProgress Parse(string? json)
    {
        if (json is null || JsonNode.Parse(json) is not JsonObject o)
        {
            return None;
        }

        return new DeletionProgress((o["found"] as JsonObject ?? []).ToDictionary(f => f.Key, f => (long)f.Value!, StringComparer.Ordinal),
            [.. (o["steps"] as JsonArray ?? []).Select(s => new PlatformDeletionStep((string)s!["step"]!, (DateTimeOffset)s["at"]!))], [.. (o["places"] as JsonArray ?? []).Select(p => (string)p!)],
            [.. (o["other_files"] as JsonArray ?? []).Select(p => (string)p!)]);
    }

    public PlatformDb.Json ToJson() => PlatformDb.Json.Of(new JsonObject
    {
        ["found"] = new JsonObject(Found.Select(f => new KeyValuePair<string, JsonNode?>(f.Key, f.Value))),
        ["steps"] = new JsonArray([.. Steps.Select(s => (JsonNode)new JsonObject { ["step"] = s.Step, ["at"] = s.At })]),
        ["places"] = new JsonArray([.. Places.Select(p => (JsonNode)p)]),
        ["other_files"] = new JsonArray([.. OtherFiles.Take(200).Select(p => (JsonNode)p)]),
    });

    public bool Done(string step) => Steps.Any(s => s.Step == step);
}

/// <summary>The SQL of a customer's leaving (slice G19); parameterized only.</summary>
internal static class OffboardingStore
{
    private const string ClosingColumns = """
        o.id, o.status, o.close_request_id, o.closed_at, o.reason, o.contact_name, o.contact_email, o.agreed_until, o.notice_sent_at, o.copy_state, o.copy_stated_via, o.copy_stated_by, o.copy_statement,
        o.copy_stated_at, o.copy_manifest_sha256, o.delete_request_id, o.legal_keep_days, o.outside_copies_until, o.outside_copies_note, o.outside_confirmed_at,
        (select u.display_name from cp.platform_users u where u.id = o.outside_confirmed_by), o.deletion_started_at, (select u.display_name from cp.platform_users u where u.id = o.deletion_started_by),
        o.progress::text, o.error_code, o.deleted_at, o.cancelled_at, o.certificate_no, o.certificate::text, o.certificate_signature, o.certificate_key_id, o.repeats_certificate_no, o.status_before
        """;

    private static T? Get<T>(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? default : r.GetFieldValue<T>(i);

    private static ClosingRow Closing(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetFieldValue<DateTimeOffset>(3), r.GetString(4), r.GetString(5), r.GetString(6), Get<DateOnly?>(r, 7),
        Get<DateTimeOffset?>(r, 8), Get<string>(r, 9), Get<string>(r, 10), Get<string>(r, 11), Get<string>(r, 12), Get<DateTimeOffset?>(r, 13), Get<string>(r, 14), Get<Guid?>(r, 15), Get<int?>(r, 16),
        Get<DateOnly?>(r, 17), Get<string>(r, 18), Get<DateTimeOffset?>(r, 19), Get<string>(r, 20), Get<DateTimeOffset?>(r, 21), Get<string>(r, 22), Get<string>(r, 23), Get<string>(r, 24),
        Get<DateTimeOffset?>(r, 25), Get<DateTimeOffset?>(r, 26), Get<string>(r, 27), Get<string>(r, 28), Get<string>(r, 29), Get<string>(r, 30), Get<string>(r, 31), r.GetString(32));

    /// <summary>The customer with their latest closing, or null. <paramref name="tx"/> given: read in it, after the caller took the locks it needs.</summary>
    public static async Task<LeavingCustomer?> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string? code, CancellationToken ct)
    {
        var key = code?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        var row = (await PlatformDb.ReadAsync(c, tx, """
            select t.id, t.code, t.name, t.status, t.country_code, t.legal_hold, d.id, d.files_held, d.stats_at,
                   exists (select 1 from cp.tenant_moves m where m.tenant_id = t.id and m.status = 'running')
                   or exists (select 1 from cp.tenant_databases x where x.tenant_id = t.id and x.status = 'creating')
                   or exists (select 1 from cp.fleet_run_tenants x join cp.fleet_runs r on r.id = x.fleet_run_id join cp.tenant_databases b on b.id = x.tenant_database_id
                              where b.tenant_id = t.id and r.status in ('running', 'paused') and x.status in ('pending', 'running'))
            from cp.tenants t left join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production'
            where t.code = $1
            """, r => new LeavingCustomer(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), Get<Guid?>(r, 6), Get<int?>(r, 7), Get<DateTimeOffset?>(r, 8), r.GetBoolean(9), null),
            ct, key).ConfigureAwait(false)).FirstOrDefault();
        if (row is null)
        {
            return null;
        }

        var closing = (await PlatformDb.ReadAsync(c, tx, $"select {ClosingColumns} from cp.tenant_offboardings o where o.tenant_id = $1 order by o.closed_at desc, o.id desc limit 1", Closing, ct, row.Id).ConfigureAwait(false)).FirstOrDefault();
        return row with { Closing = closing };
    }

    /// <summary>Takes the closing's row, then the customer's, so that a statement of the copy, a legal hold, a resume and the begin of a deletion happen one after the other. Console login only.</summary>
    public static async Task LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenantId, CancellationToken ct)
    {
        await PlatformDb.ExecuteAsync(c, tx, "select 1 from cp.tenant_offboardings where tenant_id = $1 and status in ('closed', 'deleting') for update", ct, tenantId).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(c, tx, "select 1 from cp.tenants where id = $1 for update", ct, tenantId).ConfigureAwait(false);
    }

    /// <summary>The waiting or approved request of a kind about a customer. An approval is good for 7 days (<see cref="PlatformRequestRules.Lifetime"/>), as for a move: an older one counts as none (R-3723).</summary>
    public static async Task<PlatformRequestRow?> OpenRequestAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid tenantId, IReadOnlyCollection<string> kinds, DateTimeOffset now, CancellationToken ct)
    {
        var id = await PlatformDb.ScalarAsync<Guid?>(c, tx, """
            select id from cp.platform_requests where tenant_id = $1 and kind = any($2) and ((status = 'approved' and decided_at > $4) or (status = 'pending' and expires_at > $3)) order by requested_at desc limit 1
            """, ct, tenantId, kinds.ToArray(), now, now - PlatformRequestRules.Lifetime).ConfigureAwait(false);
        return id is { } found ? await PlatformRequestStore.GetAsync(c, tx, found, now, false, ct).ConfigureAwait(false) : null;
    }

    /// <summary>Ends every waiting or approved deletion request: what it was asked and approved on no longer holds.</summary>
    public static Task<int> VoidDeletionAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid tenantId, string why, Guid by, DateTimeOffset now, CancellationToken ct) =>
        PlatformDb.ExecuteAsync(c, tx, """
            update cp.platform_requests set status = 'withdrawn', result = $4, updated_at = $3, updated_by = $2, row_version = row_version + 1
            where tenant_id = $1 and kind = 'tenant_delete' and status in ('pending', 'approved')
            """, ct, tenantId, by, now, PlatformDb.Json.Of(new { voided = why }));

    /// <summary>
    /// The same on a connection of its own with the login that owns the requests, for a change of the customer made with the console login. Called while that change holds its locks and before it is committed:
    /// if it then fails, a deletion has to be asked for again, and none goes on that should not.
    /// </summary>
    public static async Task VoidDeletionApartAsync(ControlPlaneOptions requests, Guid tenantId, string why, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(requests, ct).ConfigureAwait(false);
        await VoidDeletionAsync(c, null, tenantId, why, by, now, ct).ConfigureAwait(false);
    }
}
