using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>A finding to write (iam.sod_findings): the conflict, who, how it ended and on what.</summary>
internal sealed record SodFindingDraft(
    SodRule Rule, Guid UserId, string Kind, string Outcome, Guid? CompanyId, string? Action, string? ObjectType, Guid? ObjectId, object Detail, string? Note = null);

/// <summary>
/// The SQL of segregation of duties (slice S1.63c Build item 13; R-830 to R-835): the rules in force, what a person holds, what a change would add, what
/// a person did to a record, and the findings. Every statement is parameterized.
/// </summary>
internal static class SodStore
{
    public const string FindingAssignment = "assignment";
    public const string FindingRuntime = "runtime";
    public const string FindingReport = "report";
    public const string Refused = "refused";
    public const string Warned = "warned";
    public const string Acknowledged = "acknowledged";

    /// <summary>
    /// The customer-wide advisory lock of the gate (review S1.63c H1, R-848): taken before what a person holds is read and held to the end of the change's
    /// transaction, so two changes that each give one side of a rule are decided one after the other and the second sees the first. Access changes are rare and
    /// short, so one key costs little and cannot deadlock with another key of this gate.
    /// </summary>
    public const long GateLock = 0x53_6F_44_47_61_74_65; // "SoDGate"

    private const string RuleColumns = "id, code, name_i18n::text, severity, scope, left_code, right_code, valid_from, valid_to";

    /// <summary>The rule versions in force on the date (all scopes).</summary>
    public static Task<List<SodRule>> RulesOnAsync(NpgsqlConnection c, NpgsqlTransaction? tx, DateOnly day, CancellationToken ct) =>
        ApiClientService.ReadAsync(c, tx, $"select {RuleColumns} from iam.sod_rules where valid_from <= $1 and (valid_to is null or valid_to > $1) order by code",
            ReadRule, ct, day);

    public static SodRule ReadRule(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), Names(r.GetString(2)), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetFieldValue<DateOnly>(7),
            r.IsDBNull(8) ? null : r.GetFieldValue<DateOnly>(8));

    public static Dictionary<string, string> Names(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];

    /// <summary>The permission codes the user-scope rules of the list name (only these are read).</summary>
    public static string[] UserScopeCodes(IEnumerable<SodRule> rules) =>
        [.. rules.Where(r => r.Scope == SodRule.UserScope).SelectMany(r => new[] { r.Left, r.Right }).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// What the user holds now or later (assignments not ended before <paramref name="today"/>), own and through active groups, for active roles, limited to
    /// <paramref name="codes"/>; plus what pending held assignments of the user would give (R-832: "current and pending"), except the request being decided.
    /// </summary>
    public static async Task<List<SodHolding>> HoldingsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid userId, DateOnly today, string[] codes, Guid? exceptRequest, CancellationToken ct)
    {
        if (codes.Length == 0)
        {
            return [];
        }

        return await ApiClientService.ReadAsync(c, tx, """
            with held as (
                select ur.role_id, ur.company_id, ur.valid_from, ur.valid_to, 'user' as via from iam.user_roles ur
                where ur.user_id = $1 and (ur.valid_to is null or ur.valid_to > $2)
                union all
                select gr.role_id, gr.company_id, gr.valid_from, gr.valid_to, 'group:' || g.code from iam.user_group_roles gr
                join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = $1
                join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                where gr.valid_to is null or gr.valid_to > $2
                union all
                select (r.payload->>'roleId')::uuid, (r.payload->>'companyId')::uuid, coalesce((r.payload->>'validFrom')::date, $2), (r.payload->>'validTo')::date, 'pending'
                from iam.maker_checker_requests r
                where r.status = 'pending' and r.action_type = 'iam.role.assign' and (r.payload->>'userId')::uuid = $1 and r.id is distinct from $4
            )
            select p.code, h.role_id, ro.code, h.company_id, h.valid_from, h.valid_to, h.via from held h
            join iam.roles ro on ro.id = h.role_id and not ro.is_deleted and ro.is_active
            join iam.role_permissions rp on rp.role_id = h.role_id
            join iam.permissions p on p.id = rp.permission_id and p.retired_at is null and p.code = any($3)
            """, r => new SodHolding(r.GetString(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.GetFieldValue<DateOnly>(4),
                r.IsDBNull(5) ? null : r.GetFieldValue<DateOnly>(5), false, r.GetString(6)), ct, userId, today, codes, exceptRequest).ConfigureAwait(false);
    }

    /// <summary>The permissions of a role limited to <paramref name="codes"/>, with its code.</summary>
    public static async Task<(string RoleCode, List<string> Permissions)> RoleAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid roleId, string[] codes, CancellationToken ct)
    {
        var code = await IdentityDb.ScalarAsync<string>(c, tx, "select code from iam.roles where id = $1", ct, roleId).ConfigureAwait(false) ?? string.Empty;
        var permissions = await ApiClientService.ReadAsync(c, tx, """
            select p.code from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
            where rp.role_id = $1 and p.code = any($2)
            """, r => r.GetString(0), ct, roleId, codes).ConfigureAwait(false);
        return (code, permissions);
    }

    /// <summary>The members of a group (not system users).</summary>
    public static Task<List<Guid>> MembersAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid groupId, CancellationToken ct) =>
        ApiClientService.ReadAsync(c, tx, """
            select m.user_id from iam.user_group_members m join iam.users u on u.id = m.user_id and not u.is_deleted and not u.is_system where m.group_id = $1
            """, r => r.GetGuid(0), ct, groupId);

    /// <summary>The roles a group gives now or later, with company and dates.</summary>
    public static Task<List<(Guid RoleId, Guid? CompanyId, DateOnly From, DateOnly? To)>> GroupRolesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid groupId, DateOnly today, CancellationToken ct) =>
        ApiClientService.ReadAsync(c, tx, "select role_id, company_id, valid_from, valid_to from iam.user_group_roles where group_id = $1 and (valid_to is null or valid_to > $2)",
            r => (r.GetGuid(0), r.IsDBNull(1) ? null : (Guid?)r.GetGuid(1), r.GetFieldValue<DateOnly>(2), r.IsDBNull(3) ? null : (DateOnly?)r.GetFieldValue<DateOnly>(3)), ct, groupId, today);

    /// <summary>Everyone holding a role now or later: own assignments and active groups' members, with each assignment's company and dates.</summary>
    public static Task<List<(Guid UserId, Guid? CompanyId, DateOnly From, DateOnly? To, string Via)>> RoleHoldersAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid roleId, DateOnly today, CancellationToken ct) =>
        ApiClientService.ReadAsync(c, tx, """
            select ur.user_id, ur.company_id, ur.valid_from, ur.valid_to, 'user' from iam.user_roles ur
            join iam.users u on u.id = ur.user_id and not u.is_deleted and not u.is_system
            where ur.role_id = $1 and (ur.valid_to is null or ur.valid_to > $2)
            union all
            select m.user_id, gr.company_id, gr.valid_from, gr.valid_to, 'group:' || g.code from iam.user_group_roles gr
            join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
            join iam.user_group_members m on m.group_id = gr.group_id
            join iam.users u on u.id = m.user_id and not u.is_deleted and not u.is_system
            where gr.role_id = $1 and (gr.valid_to is null or gr.valid_to > $2)
            """, r => (r.GetGuid(0), r.IsDBNull(1) ? null : (Guid?)r.GetGuid(1), r.GetFieldValue<DateOnly>(2), r.IsDBNull(3) ? null : (DateOnly?)r.GetFieldValue<DateOnly>(3), r.GetString(4)),
            ct, roleId, today);

    /// <summary>
    /// True when <paramref name="userId"/> did <paramref name="action"/> to the record <paramref name="objectId"/> (R-831): created or changed it (change log), asked for
    /// a route or held change of that kind about it, or approved one.
    /// </summary>
    public static async Task<bool> DidAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid userId, string action, Guid objectId, CancellationToken ct)
    {
        if (SodRuleSet.ParseAction(action) is not { } parsed)
        {
            return false;
        }

        var sql = parsed.Verb switch
        {
            SodActions.Create => "select exists (select 1 from aud.change_log where entity_type = $3 and entity_id = $2 and action = 'create' and actor_user_id = $1)",
            SodActions.Change => "select exists (select 1 from aud.change_log where entity_type = $3 and entity_id = $2 and action in ('create', 'update', 'status') and actor_user_id = $1)",
            SodActions.Request => """
                select exists (select 1 from wf.workflow_instances where document_type = $3 and document_id = $2 and requester_user_id = $1)
                    or exists (select 1 from iam.maker_checker_requests where action_type = $3 and subject_id = $2 and requested_by = $1)
                """,
            _ => """
                select exists (select 1 from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
                               where i.document_type = $3 and i.document_id = $2 and t.acted_by = $1 and t.status = 'approved')
                    or exists (select 1 from iam.maker_checker_requests where action_type = $3 and subject_id = $2 and decided_by = $1 and status = 'approved')
                """,
        };
        return await IdentityDb.ScalarAsync<bool>(c, tx, sql, ct, userId, objectId, parsed.Target).ConfigureAwait(false);
    }

    /// <summary>Writes findings in the caller's transaction (an append-only table outside the change log: the row is the record).</summary>
    public static async Task WriteAsync(NpgsqlConnection c, NpgsqlTransaction tx, IEnumerable<SodFindingDraft> findings, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var f in findings)
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into iam.sod_findings (id, rule_id, user_id, kind, outcome, left_code, right_code, company_id, action, object_type, object_id, detail, note, created_at, created_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
                """, ct, Guid.CreateVersion7(now), f.Rule.Id, f.UserId, f.Kind, f.Outcome, f.Rule.Left, f.Rule.Right, f.CompanyId, f.Action, f.ObjectType, f.ObjectId,
                new JsonPayload(JsonSerializer.Serialize(f.Detail, AccessDb.JsonOptions)), f.Note, now, by).ConfigureAwait(false);
        }
    }

    /// <summary>Writes findings in a transaction of their own: a refusal is recorded although the refused work is rolled back.</summary>
    public static async Task WriteOwnAsync(NpgsqlConnection c, IReadOnlyCollection<SodFindingDraft> findings, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        if (findings.Count == 0)
        {
            return;
        }

        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await WriteAsync(c, tx, findings, by, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The detail of an assignment finding: the roles giving each side and how they are held.</summary>
    public static object Detail(SodConflict conflict, Guid? requestId) => new
    {
        left_role = conflict.Left?.RoleCode,
        left_via = conflict.Left?.Via,
        right_role = conflict.Right?.RoleCode,
        right_via = conflict.Right?.Via,
        request_id = requestId,
    };
}

/// <summary>
/// The runtime check of segregation of duties (slice S1.63c Build item 13, R-831): before a person approves a route step or a held change, each document-scope
/// rule in force naming that approval is asked whether the same person did the other side to the same record. A block rule refuses (the caller records the
/// refusal after its work is rolled back, <see cref="RecordRefusalAsync"/>); a warn rule is recorded in the decision's transaction and the decision goes on.
/// Delegation of approvals is untouched: the person acting is the one checked.
/// </summary>
public sealed class SodRuntime(ITenantConnectionProvider tenant, IClock clock)
{
    /// <summary>The verdict of one decision: the block rules (refused) and the warn rules met.</summary>
    public sealed record Verdict(IReadOnlyList<SodHit> Blocks, IReadOnlyList<SodHit> Warnings)
    {
        public static Verdict None { get; } = new([], []);

        public bool Refused => Blocks.Count > 0;
    }

    private readonly List<SodFindingDraft> _refusals = [];

    /// <summary>
    /// Checks the approval <c>approve:&lt;kind&gt;</c> of <paramref name="objectId"/> by <paramref name="userId"/>, in the decision's transaction. Warn findings are
    /// written there; block findings wait in this scope for <see cref="RecordRefusalAsync"/>.
    /// </summary>
    public async Task<Verdict> CheckApprovalAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string kind, Guid objectId, Guid? companyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var action = SodRuleSet.Action(SodActions.Approve, kind);
        if (!SodRuleSet.IsActionCode(action))
        {
            return Verdict.None;
        }

        var partners = SodRuleSet.DocumentPartners(await SodStore.RulesOnAsync(c, tx, today, ct).ConfigureAwait(false), action, today);
        var blocks = new List<SodHit>();
        var warnings = new List<SodHit>();
        var warned = new List<SodFindingDraft>();
        foreach (var (rule, other) in partners)
        {
            if (!await SodStore.DidAsync(c, tx, userId, other, objectId, ct).ConfigureAwait(false))
            {
                continue;
            }

            var hit = new SodHit(rule.Code, rule.Name, rule.Severity, userId);
            var finding = new SodFindingDraft(rule, userId, SodStore.FindingRuntime, rule.IsBlock ? SodStore.Refused : SodStore.Warned, companyId, action, kind, objectId,
                new { done = other });
            if (rule.IsBlock)
            {
                blocks.Add(hit);
                _refusals.Add(finding);
            }
            else
            {
                warnings.Add(hit);
                warned.Add(finding);
            }
        }

        if (blocks.Count == 0)
        {
            await SodStore.WriteAsync(c, tx, warned, userId, now, ct).ConfigureAwait(false);
        }

        return new Verdict(blocks, warnings);
    }

    /// <summary>Records the refusals found in this scope in a transaction of their own (called after the refused decision was rolled back).</summary>
    public async Task RecordRefusalAsync(CancellationToken ct)
    {
        if (_refusals.Count == 0)
        {
            return;
        }

        var findings = _refusals.ToList();
        _refusals.Clear();
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        await SodStore.WriteOwnAsync(c, findings, findings[0].UserId, clock.UtcNow, ct).ConfigureAwait(false);
    }
}
