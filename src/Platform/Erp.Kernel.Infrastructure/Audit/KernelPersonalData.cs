using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// The kernel's part of a person's data (contract <see cref="IPersonalDataSource"/>, slice S1.53a ruling Q1; GHR-05, FR-HRM-PRV-04): the sign-in accounts linked
/// to the person (users, roles, factors, devices, delegations, notification preferences and in-app notifications, saved views and drafts), the personal values in
/// the change log (encrypted with the person's key, spec 03 R-21) and the kept security and decision records. Secrets (password and token hashes, factor
/// secrets, recovery codes, draft contents) are never exported. Erasing the account anonymises the user rows (a user still active is never touched: the source
/// reports it as blocked) and deletes what serves only the account; erasing the audit values destroys the person's key, so every personal value the change log
/// holds for them becomes unreadable while every hash stays valid. Sessions, password history, security events, access-log rows, approval instances and tasks are
/// kept: they are append-only security and decision records.
/// </summary>
public sealed class KernelPersonalData(ITenantConnectionProvider tenant, IClock clock, IAuditContext audit, SubjectKeyService subjectKeys) : IPersonalDataSource
{
    public const string Account = "account";
    public const string AuditValues = "audit_values";
    public const string SecurityLog = "security_log";
    public const string Decisions = "decisions";

    /// <summary>A linked user who can still sign in: the account is not anonymised until the user is disabled.</summary>
    public const string ActiveUser = "privacy.blocked.active_user";

    private const int RowLimit = 1000;

    public string ModuleCode => "kernel";

    public IReadOnlyList<PersonalDataCategory> Categories => CategoryList;

    /// <summary>The categories, readable without a database (the architecture test keeps them in step with the data design).</summary>
    public static IReadOnlyList<PersonalDataCategory> CategoryList { get; } =
    [
        new(Account, PersonalDataActions.Anonymise, ["iam.users", "iam.user_credentials", "iam.mfa_devices", "iam.mfa_recovery_codes", "iam.one_time_tokens", "iam.trusted_devices",
            "iam.devices", "iam.user_roles", "iam.user_group_members", "iam.delegations", "cfg.saved_views", "cfg.form_drafts", "ntf.preferences", "ntf.in_app_items",
            "ntf.push_tokens", "itg.client_actions", "itg.upload_sessions"], "identity"),
        new(AuditValues, PersonalDataActions.Erase, ["aud.subject_keys"], "identity"),
        new(SecurityLog, PersonalDataActions.Keep, ["iam.sessions", "iam.password_history", "iam.login_attempts", "aud.security_events", "aud.access_log", "aud.change_log", "iam.sod_findings"], SecurityLog,
            "privacy.keep.security_log"),
        new(Decisions, PersonalDataActions.Keep, ["wf.workflow_instances", "wf.workflow_tasks", "iam.maker_checker_requests", "iam.support_grant_mirrors"], Decisions, "privacy.keep.decisions"),
    ];

    public async Task<PersonalDataSection> ExportAsync(PersonalDataSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var ct = cancellationToken;
        var users = subject.UserIds.ToArray();
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var tables = new List<PersonalDataTable>();
        async Task AddAsync(string table, string category, string sql, IReadOnlyDictionary<string, string>? withheld = null)
        {
            var rows = await Notifications.NotificationConsumer.ReadAsync(c, null, $"select to_jsonb(x)::text from ({sql} limit {RowLimit + 1}) x", r => (JsonObject)JsonNode.Parse(r.GetString(0))!, ct, users).ConfigureAwait(false);
            if (rows.Count > 0)
            {
                tables.Add(new PersonalDataTable(table, category, [.. rows.Take(RowLimit)], withheld ?? new Dictionary<string, string>(), rows.Count > RowLimit));
            }
        }

        if (users.Length > 0)
        {
            await AddAsync("iam.users", Account, "select id, username, email, display_name, status, language, time_zone, last_login_at, access_valid_to, created_at from iam.users where id = any($1) order by created_at, id").ConfigureAwait(false);
            await AddAsync("iam.user_roles", Account, "select r.code as role, ur.company_id, ur.valid_from, ur.valid_to, ur.reason from iam.user_roles ur join iam.roles r on r.id = ur.role_id where ur.user_id = any($1) order by ur.valid_from, ur.id").ConfigureAwait(false);
            await AddAsync("iam.mfa_devices", Account, "select kind, label, created_at, last_used_at from iam.mfa_devices where user_id = any($1) order by created_at, id",
                new Dictionary<string, string> { ["secret"] = PersonalDataWithheld.Secret }).ConfigureAwait(false);
            await AddAsync("iam.trusted_devices", Account, "select label, created_at, expires_at, last_used_at, revoked_at from iam.trusted_devices where user_id = any($1) order by created_at, id",
                new Dictionary<string, string> { ["token_hash"] = PersonalDataWithheld.Secret }).ConfigureAwait(false);
            // Phones of the mobile app (slice S1.61a): what the person registered; the hash of the installation is a secret and never exported.
            await AddAsync("iam.devices", Account, "select platform, app_version, os_version, model, label, trust_state, registered_at, last_seen_at, revoked_at, wipe_requested_at, wipe_confirmed_at from iam.devices where user_id = any($1) order by registered_at, id",
                new Dictionary<string, string> { ["install_id_hash"] = PersonalDataWithheld.Secret }).ConfigureAwait(false);
            await AddAsync("iam.delegations", Account, "select scope, valid_from, valid_to, reason from iam.delegations where from_user_id = any($1) order by valid_from, id",
                new Dictionary<string, string> { ["to_user_id"] = PersonalDataWithheld.OtherPerson }).ConfigureAwait(false);
            // The phone's sync machinery (slice S1.61b): push tokens (never the token), receipts of its actions (what and when, never the content) and uploads.
            await AddAsync("ntf.push_tokens", Account, "select provider, status, registered_at, last_used_at, ended_at, end_reason from ntf.push_tokens where user_id = any($1) order by registered_at, id",
                new Dictionary<string, string> { ["token"] = PersonalDataWithheld.Secret, ["token_hash"] = PersonalDataWithheld.Secret }).ConfigureAwait(false);
            await AddAsync("itg.client_actions", Account, "select command, outcome, captured_at, device_time, received_at, error_code from itg.client_actions where user_id = any($1) order by received_at desc, id",
                new Dictionary<string, string> { ["idempotency_key"] = PersonalDataWithheld.Secret, ["request_hash"] = PersonalDataWithheld.Secret }).ConfigureAwait(false);
            await AddAsync("itg.upload_sessions", Account, "select owner_type, file_name, declared_size, status, created_at, completed_at from itg.upload_sessions where user_id = any($1) order by created_at desc, id").ConfigureAwait(false);
            await AddAsync("ntf.preferences", Account, "select event_group, channel, enabled from ntf.preferences where user_id = any($1) order by event_group, channel").ConfigureAwait(false);
            // A notification's title and text can name other employees (a manager's approval requests): only what happened and when (review S1.53a finding 8).
            await AddAsync("ntf.in_app_items", Account, "select event_code, created_at, read_at from ntf.in_app_items where user_id = any($1) order by created_at desc, id",
                new Dictionary<string, string> { ["title"] = PersonalDataWithheld.OtherPerson, ["body"] = PersonalDataWithheld.OtherPerson }).ConfigureAwait(false);
            await AddAsync("iam.sessions", SecurityLog, "select issued_at, last_seen_at, expires_at, ip_address, user_agent, revoked_at, revoked_reason from iam.sessions where user_id = any($1) order by issued_at desc, id",
                new Dictionary<string, string> { ["refresh_token_hash"] = PersonalDataWithheld.Secret }).ConfigureAwait(false);
            // Segregation-of-duties findings about the person (slice S1.63c): which rule, what happened and when; an administrator's note is their own words.
            await AddAsync("iam.sod_findings", SecurityLog, "select r.code as rule, f.kind, f.outcome, f.action, f.created_at from iam.sod_findings f join iam.sod_rules r on r.id = f.rule_id where f.user_id = any($1) order by f.created_at desc, f.id",
                new Dictionary<string, string> { ["note"] = PersonalDataWithheld.OtherPerson }).ConfigureAwait(false);
            await AddAsync("wf.workflow_instances", Decisions, "select document_type, status, started_at, completed_at from wf.workflow_instances where requester_user_id = any($1) order by started_at desc, id").ConfigureAwait(false);
        }

        return new PersonalDataSection(ModuleCode, tables);
    }

    public async Task<IReadOnlyList<PersonalDataHolding>> HoldingsAsync(PersonalDataSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var ct = cancellationToken;
        var users = subject.UserIds.ToArray();
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var holdings = new List<PersonalDataHolding>();
        if (users.Length > 0)
        {
            var account = await CountAsync(c, "select count(*) from iam.users where id = any($1) and username not like 'erased-%'", ct, users).ConfigureAwait(false);
            var active = await CountAsync(c, "select count(*) from iam.users where id = any($1) and status in ('active', 'invited', 'locked') and not is_deleted", ct, users).ConfigureAwait(false);
            if (account > 0)
            {
                holdings.Add(new PersonalDataHolding(Account, account, active > 0 ? ActiveUser : null));
            }

            var sessions = await CountAsync(c, "select count(*) from iam.sessions where user_id = any($1)", ct, users).ConfigureAwait(false);
            if (sessions > 0)
            {
                holdings.Add(new PersonalDataHolding(SecurityLog, sessions));
            }

            var decisions = await CountAsync(c, "select count(*) from wf.workflow_instances where requester_user_id = any($1)", ct, users).ConfigureAwait(false);
            if (decisions > 0)
            {
                holdings.Add(new PersonalDataHolding(Decisions, decisions));
            }
        }

        var key = await CountAsync(c, "select count(*) from aud.subject_keys where person_id = any($1) and destroyed_at is null", ct, subject.PersonIds.ToArray()).ConfigureAwait(false);
        if (key > 0)
        {
            holdings.Add(new PersonalDataHolding(AuditValues, key));
        }

        return holdings;
    }

    public async Task<IReadOnlyList<PersonalDataErased>> EraseAsync(PersonalDataSubject subject, IReadOnlyCollection<string> categories, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(categories);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var ct = cancellationToken;
        var done = new List<PersonalDataErased>();
        if (categories.Contains(Account) && subject.UserIds.Count > 0)
        {
            done.Add(await EraseAccountsAsync(subject, ct).ConfigureAwait(false));
        }

        if (categories.Contains(AuditValues))
        {
            // Last, after every other module's changes: the entries they wrote are under the same key and become unreadable with it.
            var destroyed = 0;
            foreach (var person in subject.PersonIds)
            {
                destroyed += await subjectKeys.DestroyAsync(person, reason, ct).ConfigureAwait(false) ? 1 : 0; // merged records have keys of their own
            }

            done.Add(new PersonalDataErased(AuditValues, destroyed, 0));
        }

        return done;
    }

    private async Task<PersonalDataErased> EraseAccountsAsync(PersonalDataSubject subject, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var users = subject.UserIds.ToArray();
        await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var entries = new List<ChangeEntry>();
        void Log(string table, Guid id, string action, JsonArray changes) =>
            entries.Add(new ChangeEntry(Guid.CreateVersion7(now), now, subject.ActorId, audit.ActorKind, table, id, null, action, changes, null, audit.CorrelationId, audit.IpAddress, audit.Source, subject.ActorId));

        // A user who can still sign in is never touched (the planner refuses the category while one is active); a user already anonymised is left alone.
        var anonymised = await Notifications.NotificationConsumer.ReadAsync(c, tx, """
            update iam.users
            set username = 'erased-' || replace(id::text, '-', ''), email = 'erased-' || replace(id::text, '-', '') || '@erased.invalid', display_name = 'Erased',
                status = 'archived', updated_at = $2, updated_by = $3, row_version = row_version + 1
            where id = any($1) and status in ('disabled', 'archived') and username not like 'erased-%'
            returning id
            """, r => r.GetGuid(0), ct, users, now, subject.ActorId).ConfigureAwait(false);
        foreach (var id in anonymised)
        {
            // The values are not written again: the log says the fields were replaced, never what they held (spec 03 section 14.3).
            Log("iam.users", id, "update", [
                new JsonObject { ["field"] = "username", ["after"] = "erased" },
                new JsonObject { ["field"] = "email", ["after"] = "erased" },
                new JsonObject { ["field"] = "display_name", ["after"] = "Erased" },
                new JsonObject { ["field"] = "privacy_erasure", ["after"] = "anonymised" },
            ]);
        }

        // Phones (slice S1.61a): the registry row stays for the security log (sessions name it) without anything that describes the phone or its owner's
        // choices; the installation hash is replaced, so the phone can never be matched again.
        var phones = await Notifications.NotificationConsumer.ReadAsync(c, tx, """
            update iam.devices set install_id_hash = 'erased-' || replace(id::text, '-', ''), model = null, label = null, os_version = null, risk_signals = '{}'::jsonb, revoked_reason = case when revoked_reason is null then null else 'erased' end,
                updated_at = $2, updated_by = $3, row_version = row_version + 1
            where user_id = any($1) and user_id in (select id from iam.users where id = any($1) and username like 'erased-%') and install_id_hash not like 'erased-%'
            returning id
            """, r => r.GetGuid(0), ct, users, now, subject.ActorId).ConfigureAwait(false);
        foreach (var id in phones)
        {
            Log("iam.devices", id, "update", [new JsonObject { ["field"] = "privacy_erasure", ["after"] = "anonymised" }]);
        }

        var deleted = 0;
        string[] tables = ["iam.user_credentials", "iam.mfa_devices", "iam.mfa_recovery_codes", "iam.one_time_tokens", "iam.trusted_devices", "cfg.saved_views", "cfg.form_drafts", "ntf.in_app_items",
            "ntf.push_tokens", "itg.client_actions", "itg.upload_sessions"]; // S1.61b: the phone's sync machinery (a disabled user's phones are revoked, so nothing of it is in use)
        foreach (var table in tables)
        {
            var key = table == "iam.user_credentials" ? "user_id" : "id";
            var ids = await Notifications.NotificationConsumer.ReadAsync(c, tx,
                $"delete from {table} where user_id = any($1) and user_id in (select id from iam.users where id = any($1) and username like 'erased-%') returning {key}", r => r.GetGuid(0), ct, users).ConfigureAwait(false);
            foreach (var id in ids)
            {
                Log(table, id, "delete", [new JsonObject { ["field"] = "privacy_erasure", ["after"] = "deleted" }]);
            }

            deleted += ids.Count;
        }

        deleted += await IdentityDb.ExecuteAsync(c, tx, "delete from ntf.preferences where user_id = any($1) and user_id in (select id from iam.users where id = any($1) and username like 'erased-%')", ct, users).ConfigureAwait(false);
        await AuditDb.AppendChangesAsync(c, tx, entries, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PersonalDataErased(Account, deleted, anonymised.Count + phones.Count);
    }

    private static async Task<int> CountAsync(NpgsqlConnection c, string sql, CancellationToken ct, params object[] args) =>
        (int)(await Notifications.NotificationConsumer.ReadAsync(c, null, sql, r => r.GetInt64(0), ct, args).ConfigureAwait(false))[0];
}
