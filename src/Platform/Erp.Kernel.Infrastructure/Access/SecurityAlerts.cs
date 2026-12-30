using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The customer's security alert rules (FR-ADM-SEC-03; slice S1.74a, R-1264): a rule watches one kind of the closed list and names the people and roles to tell.
/// Every change is an <c>iam.security_alert_rule_*</c> event with its audit rows; a rule is ended, never deleted. The fixed alerts of release 1.0 (<see cref="Jobs.OpsAlerts"/>)
/// are not rules and cannot be switched off here (floor, R-1251). The rules belong to the whole customer: every right is asked for all companies (S1.98).
/// </summary>
public sealed class SecurityAlertService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller) : ISecurityAlertRules
{
    public const string Added = "iam.security_alert_rule_added";
    public const string Changed = "iam.security_alert_rule_changed";
    public const string Ended = "iam.security_alert_rule_ended";
    private const string Aggregate = "iam.security_alert_rule";

    public async Task<IReadOnlyList<SecurityAlertRuleView>?> ListAsync(CancellationToken cancellationToken)
    {
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.AlertsRead, null, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var rules = await ApiClientService.ReadAsync(c, tx, """
            select id, code, name, kind, threshold, window_minutes, recipient_user_ids, recipient_role_codes, is_active, ended_at, checked_until, row_version
            from iam.security_alert_rules order by ended_at is not null, lower(code)
            """, Map, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var shown = new List<SecurityAlertRuleView>(rules.Count);
        foreach (var rule in rules)
        {
            shown.Add(rule.EndedAt is not null ? rule : rule with
            {
                Reaches = (await SecurityAlertJob.RecipientsAsync(c, tx, [.. rule.RecipientUserIds], [.. rule.RecipientRoleCodes], now, cancellationToken).ConfigureAwait(false)).Count,
            });
        }

        return shown;
    }

    public async Task<AccessResult> AddAsync(SecurityAlertRuleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.AlertsManage, null, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        if (SecurityAlertRuleChecks.Problem(request.Code, request.Name, request.Kind, request.Threshold, request.WindowMinutes, request.RecipientUserIds, request.RecipientRoleCodes) is { } problem)
        {
            return AccessResult.Invalid(problem);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await RecipientProblemAsync(c, tx, request, cancellationToken).ConfigureAwait(false) is { } recipients)
        {
            return AccessResult.Invalid(recipients);
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.security_alert_rules where lower(code) = lower($1))", cancellationToken, request.Code!.Trim()).ConfigureAwait(false))
        {
            return AccessResult.Conflict("errors.security_alerts.code_taken");
        }

        var id = Guid.CreateVersion7(now);
        var by = actor.UserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.security_alert_rules (id, code, name, kind, threshold, window_minutes, recipient_user_ids, recipient_role_codes, is_active, checked_until,
                created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $10, $11, $10, $11)
            """, cancellationToken, id, request.Code!.Trim(), request.Name!.Trim(), request.Kind, request.Threshold, request.WindowMinutes,
            (request.RecipientUserIds ?? []).ToArray(), (request.RecipientRoleCodes ?? []).ToArray(), request.Active ?? true, now, by).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, Added, Aggregate, id, by, now, Payload(request), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    public async Task<AccessResult> ChangeAsync(Guid id, SecurityAlertRuleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.AlertsManage, null, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = (await ApiClientService.ReadAsync(c, tx, """
            select id, code, name, kind, threshold, window_minutes, recipient_user_ids, recipient_role_codes, is_active, ended_at, checked_until, row_version
            from iam.security_alert_rules where id = $1 for update
            """, Map, cancellationToken, id).ConfigureAwait(false)).SingleOrDefault();
        if (current is null)
        {
            return AccessResult.NotFound;
        }

        if (current.EndedAt is not null)
        {
            return AccessResult.Conflict("errors.security_alerts.ended");
        }

        if (request.RowVersion != current.RowVersion)
        {
            return AccessResult.Conflict(AccessAdministrationService.ConcurrencyConflict);
        }

        var merged = new SecurityAlertRuleRequest(current.Code, request.Name ?? current.Name, current.Kind,
            request.Threshold ?? current.Threshold, request.WindowMinutes ?? current.WindowMinutes,
            request.RecipientUserIds ?? current.RecipientUserIds, request.RecipientRoleCodes ?? current.RecipientRoleCodes, request.Active ?? current.Active, null);
        if ((request.Code is not null && !string.Equals(request.Code, current.Code, StringComparison.Ordinal)) || (request.Kind is not null && request.Kind != current.Kind))
        {
            return AccessResult.Invalid("errors.security_alerts.code_kind_fixed");
        }

        if (SecurityAlertRuleChecks.Problem(merged.Code, merged.Name, merged.Kind, merged.Threshold, merged.WindowMinutes, merged.RecipientUserIds, merged.RecipientRoleCodes) is { } problem)
        {
            return AccessResult.Invalid(problem);
        }

        if (await RecipientProblemAsync(c, tx, merged, cancellationToken).ConfigureAwait(false) is { } recipients)
        {
            return AccessResult.Invalid(recipients);
        }

        var by = actor.UserId;
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.security_alert_rules set name = $2, threshold = $3, window_minutes = $4, recipient_user_ids = $5, recipient_role_codes = $6, is_active = $7,
                checked_until = case when not is_active and $7 then $8 else checked_until end, updated_at = $8, updated_by = $9, row_version = row_version + 1
            where id = $1
            """, cancellationToken, id, merged.Name!.Trim(), merged.Threshold, merged.WindowMinutes, merged.RecipientUserIds!.ToArray(), merged.RecipientRoleCodes!.ToArray(),
            merged.Active ?? true, now, by).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, Changed, Aggregate, id, by, now, Payload(merged), cancellationToken).ConfigureAwait(false);
        await TellAsync(c, tx, id, merged.Name!.Trim(), [.. current.RecipientUserIds, .. merged.RecipientUserIds!], [.. current.RecipientRoleCodes, .. merged.RecipientRoleCodes!], by, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    public async Task<AccessResult> EndAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.AlertsManage, null, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        var now = clock.UtcNow;
        var by = actor.UserId;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ended = await IdentityDb.ExecuteAsync(c, tx, """
            update iam.security_alert_rules set ended_at = $2, is_active = false, updated_at = $2, updated_by = $3, row_version = row_version + 1
            where id = $1 and ended_at is null
            """, cancellationToken, id, now, by).ConfigureAwait(false);
        if (ended == 0)
        {
            return await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.security_alert_rules where id = $1)", cancellationToken, id).ConfigureAwait(false)
                ? AccessResult.Conflict("errors.security_alerts.ended")
                : AccessResult.NotFound;
        }

        await AccessDb.RaiseAsync(c, tx, Ended, Aggregate, id, by, now, new { ended_at = now }, cancellationToken).ConfigureAwait(false);
        var rule = (await ApiClientService.ReadAsync(c, tx, "select name, recipient_user_ids, recipient_role_codes from iam.security_alert_rules where id = $1",
            r => (Name: r.GetString(0), Users: r.GetFieldValue<Guid[]>(1), Roles: r.GetFieldValue<string[]>(2)), cancellationToken, id).ConfigureAwait(false)).Single();
        await TellAsync(c, tx, id, rule.Name, rule.Users, rule.Roles, by, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    /// <summary>
    /// Review S1.74a1 L6: the people a rule alerts, before and after a change or its end, are told an administrator changed it, so nobody is quietly taken off an alert.
    /// The person who made the change is not told of their own change.
    /// </summary>
    private static async Task TellAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, string name, Guid[] users, string[] roles, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        var recipients = (await SecurityAlertJob.RecipientsAsync(c, tx, [.. users.Distinct()], [.. roles.Distinct(StringComparer.Ordinal)], now, ct).ConfigureAwait(false))
            .Where(u => u != by).ToList();
        if (recipients.Count > 0)
        {
            await IdentityDb.RaiseAsync(c, tx, SecurityAlertKinds.RuleChangedEvent, id, by, now, new { recipients, rule = name }, ct, "iam.security_alert_rule").ConfigureAwait(false);
        }
    }

    private static async Task<string?> RecipientProblemAsync(NpgsqlConnection c, NpgsqlTransaction tx, SecurityAlertRuleRequest request, CancellationToken cancellationToken)
    {
        var users = (request.RecipientUserIds ?? []).ToArray();
        var roles = (request.RecipientRoleCodes ?? []).ToArray();
        var knownUsers = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.users where id = any($1) and not is_deleted and not is_system", cancellationToken, users).ConfigureAwait(false);
        var knownRoles = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.roles where code = any($1) and not is_deleted", cancellationToken, (object)roles).ConfigureAwait(false);
        return knownUsers != users.Length || knownRoles != roles.Length ? "errors.security_alerts.recipients_invalid" : null;
    }

    private static object Payload(SecurityAlertRuleRequest r) => new
    {
        code = r.Code,
        name = r.Name,
        kind = r.Kind,
        threshold = r.Threshold,
        window_minutes = r.WindowMinutes,
        recipient_user_ids = r.RecipientUserIds,
        recipient_role_codes = r.RecipientRoleCodes,
        active = r.Active ?? true,
    };

    private static SecurityAlertRuleView Map(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5),
        r.GetFieldValue<Guid[]>(6), r.GetFieldValue<string[]>(7), r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9),
        r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10), r.GetInt64(11));
}

/// <summary>
/// The job <see cref="SecurityAlertKinds.Job"/> (every minute; FR-ADM-SEC-03, R-1264): for each active rule, reads what happened after the rule's <c>checked_until</c>,
/// and when anything matched raises one <see cref="SecurityAlertKinds.Event"/> notification to the rule's people and the active holders of its roles, then moves
/// <c>checked_until</c> forward in the same transaction (so a failed run is repeated, never skipped). Facts only: the notice names the rule and the count, never a value.
/// </summary>
public sealed class SecurityAlertJob : IJobHandler
{
    public string Code => SecurityAlertKinds.Job;

    /// <summary>
    /// How far behind the clock the job reads (review S1.74a1 M5): an event is stamped when it is written but seen only when its transaction commits, so the job reads up
    /// to this long ago and moves its mark there; an event committed within this time after its stamp is read on the next run instead of being passed over.
    /// </summary>
    public static readonly TimeSpan ReadLag = TimeSpan.FromMinutes(2);

    private static readonly string[] NewAdminEvents = [AccessEvents.RoleAssigned, AccessEvents.GroupRoleAssigned, AccessEvents.GroupMemberAdded];
    private static readonly string[] PermissionEvents = [AccessEvents.RolePermissionsChanged, AccessEvents.RoleFieldPoliciesChanged, AccessEvents.RoleDataScopesChanged];

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = job.Services.GetRequiredService<IClock>().UtcNow;
        var upTo = now - ReadLag;
        await using var c = await IdentityDb.OpenAsync(job.Services.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var rules = await ApiClientService.ReadAsync(c, null, """
            select id, code, name, kind, threshold, window_minutes, recipient_user_ids, recipient_role_codes, coalesce(checked_until, created_at)
            from iam.security_alert_rules where is_active and ended_at is null order by code
            """, r => (Id: r.GetGuid(0), Code: r.GetString(1), Name: r.GetString(2), Kind: r.GetString(3), Threshold: r.IsDBNull(4) ? (int?)null : r.GetInt32(4),
                Window: r.IsDBNull(5) ? (int?)null : r.GetInt32(5), Users: r.GetFieldValue<Guid[]>(6), Roles: r.GetFieldValue<string[]>(7), From: r.GetFieldValue<DateTimeOffset>(8)),
            cancellationToken).ConfigureAwait(false);
        var evidence = job.Services.GetServices<EvidenceLooks>().ToList();
        var raised = 0;
        foreach (var rule in rules.Where(r => r.From < upTo))
        {
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var matches = await MatchesAsync(c, tx, rule.Kind, rule.Threshold, rule.Window, rule.From, upTo, evidence, cancellationToken).ConfigureAwait(false);
            if (matches > 0)
            {
                var recipients = await RecipientsAsync(c, tx, rule.Users, rule.Roles, now, cancellationToken).ConfigureAwait(false);
                if (recipients.Count > 0)
                {
                    await IdentityDb.RaiseAsync(c, tx, SecurityAlertKinds.Event, rule.Id, BaselineSeed.SystemUserId, now, new
                    {
                        recipients,
                        rule = rule.Name,
                        kind = rule.Kind,
                        count = matches.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    }, cancellationToken, "iam.security_alert_rule").ConfigureAwait(false);
                    raised++;
                }
            }

            await IdentityDb.ExecuteAsync(c, tx, "update iam.security_alert_rules set checked_until = $2 where id = $1", cancellationToken, rule.Id, upTo).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"{rules.Count} rule(s) checked, {raised} alert(s) raised.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>How many times the rule matched in (<paramref name="from"/>, <paramref name="to"/>].</summary>
    internal static async Task<int> MatchesAsync(NpgsqlConnection c, NpgsqlTransaction tx, string kind, int? threshold, int? window, DateTimeOffset from, DateTimeOffset to, IReadOnlyList<EvidenceLooks> evidence, CancellationToken ct)
    {
        switch (kind)
        {
            case SecurityAlertKinds.RepeatedFailures:
            {
                var span = TimeSpan.FromMinutes(window ?? 1);
                var failures = await ApiClientService.ReadAsync(c, tx, """
                    select subject, details ->> 'ip_address', occurred_at from aud.security_events
                    where event_type = 'iam.sign_in_failed' and occurred_at > $1 and occurred_at <= $2 order by occurred_at
                    """, r => (Account: r.IsDBNull(0) ? null : r.GetString(0), Address: r.IsDBNull(1) ? null : r.GetString(1), At: r.GetFieldValue<DateTimeOffset>(2)),
                    ct, from - span, to).ConfigureAwait(false);
                var count = 0;
                foreach (var group in failures.Where(f => f.Account is not null).GroupBy(f => f.Account!, StringComparer.Ordinal)
                    .Concat(failures.Where(f => f.Address is not null).GroupBy(f => "ip:" + f.Address, StringComparer.Ordinal)))
                {
                    count += SecurityAlertRuleChecks.Crossings([.. group.Select(g => g.At)], threshold ?? int.MaxValue, span, from).Count;
                }

                return count;
            }

            case SecurityAlertKinds.NewAdmin:
            {
                var events = await ApiClientService.ReadAsync(c, tx, """
                    select event_type, details from aud.security_events where event_type = any($1) and occurred_at > $2 and occurred_at <= $3
                    """, r => (Type: r.GetString(0), Details: JsonDocument.Parse(r.GetString(1)).RootElement.Clone()), ct, NewAdminEvents, from, to).ConfigureAwait(false);
                var count = 0;
                foreach (var (type, details) in events)
                {
                    var payload = details.TryGetProperty("payload", out var p) ? p : default;
                    var sensitive = type == AccessEvents.GroupMemberAdded
                        ? details.TryGetProperty("entity_id", out var g) && Guid.TryParse(g.GetString(), out var group)
                          && await IdentityDb.ScalarAsync<bool>(c, tx, """
                              select exists (select 1 from iam.user_group_roles gr join iam.role_permissions rp on rp.role_id = gr.role_id join iam.permissions pe on pe.id = rp.permission_id
                                             where gr.group_id = $1 and pe.is_sensitive)
                              """, ct, group).ConfigureAwait(false)
                        : payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("role", out var role) && role.GetString() is { } code
                          && await IdentityDb.ScalarAsync<bool>(c, tx, """
                              select exists (select 1 from iam.roles ro join iam.role_permissions rp on rp.role_id = ro.id join iam.permissions pe on pe.id = rp.permission_id
                                             where ro.code = $1 and pe.is_sensitive)
                              """, ct, code).ConfigureAwait(false);
                    count += sensitive ? 1 : 0;
                }

                return count;
            }

            case SecurityAlertKinds.BulkExport:
                return (int)await IdentityDb.ScalarAsync<long>(c, tx, """
                    select count(*) from itg.export_jobs where finished_at > $1 and finished_at <= $2 and status = 'done'
                      and (row_count >= $3 or coalesce(cardinality(sensitive_classes), 0) > 0)
                    """, ct, from, to, threshold ?? int.MaxValue).ConfigureAwait(false);
            case SecurityAlertKinds.PermissionChange:
                return (int)await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from aud.security_events where event_type = any($1) and occurred_at > $2 and occurred_at <= $3",
                    ct, PermissionEvents, from, to).ConfigureAwait(false);
            case SecurityAlertKinds.LicenceChange:
                return (int)await IdentityDb.ScalarAsync<long>(c, tx, """
                    select count(*) from aud.security_events where event_type like 'kernel.licence.%' and event_type not in ($1, $2) and occurred_at > $3 and occurred_at <= $4
                    """, ct, LicenceEvents.LimitWarning, LicenceEvents.LimitReached, from, to).ConfigureAwait(false);
            case SecurityAlertKinds.EvidenceAccess:
                return await EvidenceLookersAsync(c, tx, threshold ?? int.MaxValue, from, to, evidence, ct).ConfigureAwait(false);
            default:
                return 0;
        }
    }

    /// <summary>
    /// X1 (R-3332, FR-HRM-PRV-05): how many times somebody reached <paramref name="threshold"/> looks at other people's evidence on one day (UTC, as the name lists of the access log, R-600) in the time read
    /// now: once per person and day, never for the looks after it. The entries of the day before the time read count, so the number is reached whatever the job's rhythm.
    /// </summary>
    private static async Task<int> EvidenceLookersAsync(NpgsqlConnection c, NpgsqlTransaction tx, int threshold, DateTimeOffset from, DateTimeOffset to, IReadOnlyList<EvidenceLooks> evidence, CancellationToken ct)
    {
        string[] All(Func<EvidenceLooks, IReadOnlyList<string>> of) => [.. evidence.SelectMany(of).Distinct(StringComparer.Ordinal)];
        var firstDay = new DateTimeOffset(from.UtcDateTime.Date, TimeSpan.Zero);
        return (int)await IdentityDb.ScalarAsync<long>(c, tx, """
            select count(*) from (
                select l.actor_user_id
                from aud.access_log l
                where l.occurred_at >= $1 and l.occurred_at <= $3
                  and ((l.entity_type = any($4) and l.fields && $5 and l.view_scope is not null and l.row_count > 0
                            and not exists (select 1 from unnest($8::text[]) as counts(ending) where right(l.view_scope, length(counts.ending)) = counts.ending))
                       or (l.entity_type = 'doc.files' and exists (select 1 from doc.files f where f.id = l.entity_id and f.owner_type = any($6) and f.created_by <> l.actor_user_id)))
                group by l.actor_user_id, (l.occurred_at at time zone 'UTC')::date
                having count(*) >= $7 and count(*) filter (where l.occurred_at <= $2) < $7) reached
            """, ct, firstDay, from, to, All(e => e.Resources), All(e => e.Fields), All(e => e.FileOwnerTypes), threshold, All(e => e.CountsOnly)).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<Guid>> RecipientsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid[] users, string[] roles, DateTimeOffset now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return await ApiClientService.ReadAsync(c, tx, """
            select u.id from iam.users u
            where not u.is_deleted and not u.is_system and u.status = 'active'
              and (u.id = any($1)
                   or exists (select 1 from iam.user_roles ur join iam.roles r on r.id = ur.role_id
                              where ur.user_id = u.id and r.code = any($2) and not r.is_deleted and ur.valid_from <= $3 and (ur.valid_to is null or ur.valid_to > $3))
                   or exists (select 1 from iam.user_group_members m join iam.user_group_roles gr on gr.group_id = m.group_id join iam.roles r on r.id = gr.role_id
                              where m.user_id = u.id and r.code = any($2) and not r.is_deleted and gr.valid_from <= $3 and (gr.valid_to is null or gr.valid_to > $3)))
            order by u.id
            """, r => r.GetGuid(0), ct, users, roles, today).ConfigureAwait(false);
    }
}
