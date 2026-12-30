using System.Text.Json;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>Reads and writes <c>cp.platform_requests</c> (slice S1.17b); parameterized SQL only. A waiting request past its end shows as expired.</summary>
internal static class PlatformRequestStore
{
    /// <summary>
    /// Holds everybody else who asks for something about the same customer until this transaction ends, so "is there an open request of this kind" and the new
    /// request are one step (G31, A34). An advisory lock on purpose: these requests are written with the API host's login (<c>cp_api</c>), which may only read
    /// <c>cp.tenants</c>, and PostgreSQL asks for the right to change a row before it locks one. What the caller then reads is the state after the wait.
    /// </summary>
    public static Task<int> LockCustomerAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenantId, CancellationToken ct) =>
        PlatformDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtextextended('cp.platform_requests:' || $1::text, 0))", ct, tenantId.ToString());

    public static async Task<Guid> InsertAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, Guid requestedBy, string kind, Guid? tenantId, Guid? targetUserId, string reason, object payload, CancellationToken ct)
    {
        var id = Guid.CreateVersion7(now);
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.platform_requests (id, kind, tenant_id, target_user_id, reason, payload, requested_by, requested_at, expires_at, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, 'pending', $8, $7, $8, $7)
            """, ct, id, kind, tenantId, targetUserId, reason, PlatformDb.Json.Of(payload), requestedBy, now, now + PlatformRequestRules.Lifetime).ConfigureAwait(false);
        return id;
    }

    private const string Select = """
        select r.id, r.kind, r.status, t.code, r.target_user_id, tu.email, r.reason, r.payload::text, r.requested_by, ru.email, r.requested_at, r.expires_at,
               r.decided_by, du.email, r.decided_at, r.decision_note, r.applied_by, au.email, r.applied_at, r.result::text
        from cp.platform_requests r
        left join cp.tenants t on t.id = r.tenant_id
        left join cp.platform_users tu on tu.id = r.target_user_id
        join cp.platform_users ru on ru.id = r.requested_by
        left join cp.platform_users du on du.id = r.decided_by
        left join cp.platform_users au on au.id = r.applied_by
        """;

    public static PlatformRequestRow Map(NpgsqlDataReader r, DateTimeOffset now)
    {
        var expires = r.GetFieldValue<DateTimeOffset>(11);
        return new PlatformRequestRow(r.GetGuid(0), r.GetString(1), PlatformRequestRules.ShownStatus(r.GetString(1), r.GetString(2), expires, r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14), now),
            r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), JsonDocument.Parse(r.GetString(7)).RootElement.Clone(),
            r.GetGuid(8), r.GetString(9), r.GetFieldValue<DateTimeOffset>(10), expires, r.IsDBNull(12) ? null : r.GetGuid(12), r.IsDBNull(13) ? null : r.GetString(13),
            r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14), r.IsDBNull(15) ? null : r.GetString(15), r.IsDBNull(16) ? null : r.GetGuid(16), r.IsDBNull(17) ? null : r.GetString(17),
            r.IsDBNull(18) ? null : r.GetFieldValue<DateTimeOffset>(18), r.IsDBNull(19) ? null : JsonDocument.Parse(r.GetString(19)).RootElement.Clone());
    }

    public static async Task<PlatformRequestRow?> GetAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, DateTimeOffset now, bool forUpdate, CancellationToken ct) =>
        (await PlatformDb.ReadAsync(c, tx, Select + " where r.id = $1" + (forUpdate ? " for update of r" : string.Empty), r => Map(r, now), ct, id).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>Whether a request <c>r</c> is still open at a moment: waiting and not past its end, or approved, not yet applied and still good (<see cref="PlatformRequestRules.ShownStatus"/> in SQL).</summary>
    public static string OpenSql(string now, string agingKinds, string approvedAfter) =>
        $"((r.status = 'pending' and r.expires_at > {now}) or (r.status = 'approved' and (r.kind <> all({agingKinds}) or r.decided_at > {approvedAfter})))";

    /// <summary>Open requests (<see cref="OpenSql"/>), the caller's own, or the latest of all.</summary>
    public static Task<List<PlatformRequestRow>> ListAsync(NpgsqlConnection c, string view, Guid callerId, string? tenantCode, DateTimeOffset now, CancellationToken ct) =>
        PlatformDb.ReadAsync(c, null, Select + $"""

            where ($1::text is null or t.code = $1)
              and (($2 = 'all') or ($2 = 'mine' and r.requested_by = $3)
                   or ($2 = 'open' and {OpenSql("$4", "$5", "$6")}))
            order by r.requested_at desc, r.id desc
            limit 200
            """, r => Map(r, now), ct, tenantCode, view, callerId, now, PlatformRequestRules.AgingApprovals.ToArray(), now - PlatformRequestRules.Lifetime);

    /// <summary>
    /// The administrators <c>migrate</c> made who have not activated yet and whom <paramref name="caller"/> may not send a new activation link (review G31 M2). Whoever re-links an account can never have
    /// that person approve their requests (<see cref="TouchedAsync"/>), and nobody else is there who could: the link comes from the server (<c>platform admin-link</c>), which bars nobody.
    /// </summary>
    public static Task<List<Guid>> LinkOnServerAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid caller, CancellationToken ct) =>
        PlatformDb.ReadAsync(c, tx, """
            with touched as (
                select coalesce(details ->> 'user', details -> 'change' ->> 'user') as person from cp.platform_audit
                where platform_user_id = $1 and outcome = 'success' and action in ('platform.users.create', 'platform.users.reset_sign_in', 'platform.users.activation_link')),
            admins as (
                select u.id, u.created_by, u.mfa_enrolled, exists (select 1 from touched t where t.person = u.id::text) as touched
                from cp.platform_users u where u.role = 'platform_admin' and u.status = 'active' and not u.is_deleted and u.id <> $1)
            select a.id from admins a
            where a.created_by = a.id and not a.mfa_enrolled and not a.touched
              and not exists (select 1 from admins o where o.id <> a.id and o.mfa_enrolled and not o.touched)
            """, r => r.GetGuid(0), ct, caller);

    /// <summary>True when <paramref name="asker"/> created, reset or re-linked the account of <paramref name="person"/> (the platform audit; S1.17a review finding 4).</summary>
    public static Task<bool> TouchedAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid asker, Guid person, CancellationToken ct) =>
        PlatformDb.ScalarAsync<bool>(c, tx, """
            select exists (select 1 from cp.platform_audit
                           where platform_user_id = $1 and outcome = 'success'
                             and action in ('platform.users.create', 'platform.users.reset_sign_in', 'platform.users.activation_link')
                             and (details ->> 'user' = $2::text or details -> 'change' ->> 'user' = $2::text))
            """, ct, asker, person);

    public static Task<int> SetStatusAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, string status, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        PlatformDb.ExecuteAsync(c, tx, "update cp.platform_requests set status = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", ct, id, status, now, actor);

    /// <summary>
    /// Says what became of an approved request, on a connection of its own with the login that owns the requests (<paramref name="requests"/>): the login that changes customers has no right to them (G19, R-3372).
    /// False when it is not approved any more. Called before the change is committed where the change must not happen without the approval: if the commit then fails, the approval is used up and nothing was changed.
    /// </summary>
    public static async Task<bool> EndApprovedAsync(ControlPlaneOptions requests, Guid id, string status, Guid by, DateTimeOffset now, object result, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(requests, ct).ConfigureAwait(false);
        return await PlatformDb.ExecuteAsync(c, null, """
            update cp.platform_requests set status = $2, applied_by = $3, applied_at = $4, result = $5, updated_at = $4, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'approved'
            """, ct, id, status, by, now, PlatformDb.Json.Of(result)).ConfigureAwait(false) == 1;
    }
}
