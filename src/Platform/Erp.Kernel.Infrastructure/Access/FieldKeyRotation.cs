using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The field-key rotation of an on-premises installation (S1.74a2, FR-ADM-SEC-04, rulings R-1265, R-1380). A tenant administrator asks; a second person with
/// <see cref="SecurityAdminPermissions.KeysRotate"/> approves (FR-XM-32, the kernel's held changes); the approval queues the job
/// <see cref="FieldKeyRotationNames.Job"/> (<see cref="FieldKeyRotationJob"/>). In SaaS the keys are the vendor's: the page shows their status only.
/// </summary>
public sealed class FieldKeyRotationService(ITenantConnectionProvider tenant, ICurrentActor actor, IClock clock, IPermissionChecker permissions, IHeldChanges held,
    IServiceProvider services) : IFieldKeyRotation
{
    public async Task<AccessResult> RequestAsync(string? reason, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SecurityAdminPermissions.KeysRotate, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden("errors.access.forbidden");
        }

        if (!FieldKeyRotationRules.Allowed(services))
        {
            return AccessResult.Conflict(FieldKeyRotationRules.VendorManaged);
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
        {
            return AccessResult.Invalid("errors.keys.reason_required");
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('iam.field_key.rotate'))", cancellationToken).ConfigureAwait(false);
        if (await FieldKeyRotationRules.BusyAsync(c, tx, cancellationToken).ConfigureAwait(false) is { } busy)
        {
            return AccessResult.Conflict(busy);
        }

        var now = clock.UtcNow;
        var request = await held.SubmitAsync(new HeldChangeRequest(FieldKeyRotationNames.Kind, "iam.field_keys", FieldKeyRotationRules.Subject, new JsonObject { ["key"] = "field_values" }.ToJsonString(),
            reason.Trim()), tx, cancellationToken).ConfigureAwait(false);
        await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, FieldKeyRotationNames.Requested, actor.UserId.ToString(), "iam.field_keys", Severities.Warning,
            new JsonObject { ["request_id"] = request.ToString(), ["reason"] = reason.Trim() }, actor.UserId), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Pending(request);
    }
}

/// <summary>Shared checks of the rotation.</summary>
public static class FieldKeyRotationRules
{
    public const string VendorManaged = "errors.keys.vendor_managed";

    /// <summary>The subject of the held request: the customer's field keys (one set per customer database).</summary>
    public static readonly Guid Subject = new("0e1d0000-0000-4000-8000-00000000f1e1");
    public const string Pending = "errors.keys.rotation_pending";
    public const string Running = "errors.keys.rotation_running";

    /// <summary>On premises only (R-1265): the host's deployment mode decides, never a value of the request.</summary>
    public static bool Allowed(IServiceProvider services) =>
        services.GetService<ControlPlaneOptions>() is { DeploymentMode: DeploymentModes.OnPrem };

    /// <summary>Why a new rotation cannot start now: one waits for approval, or one is queued or running.</summary>
    public static async Task<string?> BusyAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.maker_checker_requests where action_type = $1 and status = 'pending')", ct,
                FieldKeyRotationNames.Kind).ConfigureAwait(false))
        {
            return Pending;
        }

        return await IdentityDb.ScalarAsync<bool>(c, tx, """
            select exists (select 1 from job.runs r join job.definitions d on d.id = r.definition_id where d.code = $1 and r.status in ('queued', 'running'))
            """, ct, FieldKeyRotationNames.Job).ConfigureAwait(false) ? Running : null;
    }
}

/// <summary>The second person's approval: queues the rotation job in the approval's transaction (S1.74a2, R-1380).</summary>
public sealed class FieldKeyRotationHandler(IServiceProvider services) : IHeldChangeHandler, ICustomerWideHeldChange
{
    public string Kind => FieldKeyRotationNames.Kind;

    public string ApprovePermission => SecurityAdminPermissions.KeysRotate;

    // It belongs to the whole customer: somebody else must be able to decide it for all companies (R-2980).
    Task<IReadOnlyList<string>?> ICustomerWideHeldChange.NeededForAllCompaniesAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>?>([ApprovePermission]);

    // It belongs to the whole customer, so only an approver for all companies sees or decides it (S1.94, R-2860).
    public Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        services.GetRequiredService<ICallerAccess>().CoversCompanyAsync(ApprovePermission, null, cancellationToken).AsTask();

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (!FieldKeyRotationRules.Allowed(services))
        {
            return new HeldChangeProblem(FieldKeyRotationRules.VendorManaged);
        }

        var tx = (NpgsqlTransaction)transaction;
        return await IdentityDb.ScalarAsync<bool>(tx.Connection!, tx, """
            select exists (select 1 from job.runs r join job.definitions d on d.id = r.definition_id where d.code = $1 and r.status in ('queued', 'running'))
            """, cancellationToken, FieldKeyRotationNames.Job).ConfigureAwait(false)
            ? new HeldChangeProblem(FieldKeyRotationRules.Running)
            : null;
    }

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await CheckAsync(change, transaction, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        var by = services.GetRequiredService<ICurrentActor>().UserId;
        var parameters = JsonSerializer.SerializeToElement(new { request_id = change.RequestId.ToString("D") });
        await services.GetRequiredService<IJobRequests>().QueueAsync(new JobRequest(FieldKeyRotationNames.Job, null, parameters, by), transaction, cancellationToken).ConfigureAwait(false);
        return null;
    }

    public Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult(new HeldChangeDescription(new Dictionary<string, string> { ["en"] = "Field encryption key", ["ur"] = "فیلڈ انکرپشن کلید" },
            [new HeldChangeDetail("keys.held.rotation", "key", Text: "keys.held.rotation_field_values")]));
}

/// <summary>
/// Settings of the rotation job (review S1.74a2 M4, R-1389): how long it waits for every running process to acknowledge a version (<c>iam.field_key_hosts</c>) before
/// the attempt fails (and is retried from its checkpoint), which processes count (those seen within <see cref="HostWindow"/>), rows per chunk, and a hook after each
/// committed chunk for tests.
/// </summary>
public sealed record FieldKeyRotationOptions(TimeSpan AckTimeout, TimeSpan HostWindow, int ChunkRows = 200, Func<int, CancellationToken, Task>? AfterChunk = null)
{
    public static FieldKeyRotationOptions Default { get; } = new(TimeSpan.FromMinutes(30), FieldKeyCache.DefaultRefresh * 3);

    public const string HostsNotReady = "errors.keys.hosts_not_ready";
}

/// <summary>
/// The rotation job (S1.74a2, R-1380), resumable by its checkpoint:
/// <list type="number">
/// <item><b>prepare</b>: key version n+1 is written to the secret store and made readable (not yet used); the job then waits until every process seen recently
/// acknowledges that it can read it (<c>iam.field_key_hosts</c>, review M4: an acknowledgement, never a timed guess; a process with its own copy of the secrets
/// never acknowledges, and the rotation stops there and says which);</item>
/// <item><b>switch</b>: new values use version n+1 from now on; the job waits until every process encrypts with it;</item>
/// <item><b>re-encrypt</b>: each registered column (<see cref="FieldKeyColumns"/>), 200 rows a chunk, every value of an older version opened with its column's
/// purpose and sealed again with the new version, only if the row still holds the value read; a row whose table refuses the change (a locked or append-only
/// record) and a value that does not open with its column's purpose stay as they are and are counted; the columns whose table refuses every change
/// (<see cref="FieldKeyColumns.NeverChanged"/>) come last and are only counted, in one step each (R-2158);</item>
/// <item><b>finish</b>: a security event with the counts and the columns not covered.</item>
/// </list>
/// Older versions are never removed: a value left under one stays readable. Blind indexes keep version 1, so no lookup changes. No value is logged.
/// </summary>
public sealed class FieldKeyRotationJob : IJobHandler
{
    public string Code => FieldKeyRotationNames.Job;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var secrets = sp.GetRequiredService<ISecretStore>();
        var code = sp.GetRequiredService<ITenantContext>().TenantCode;
        var clock = sp.GetRequiredService<IClock>();
        var settings = sp.GetService<FieldKeyRotationOptions>() ?? FieldKeyRotationOptions.Default;
        var connections = sp.GetRequiredService<ITenantConnectionProvider>();
        var lists = sp.GetServices<FieldKeyColumns>().ToList();
        var neverChanged = lists.SelectMany(m => m.NeverChanged).ToHashSet(StringComparer.Ordinal);
        var state = job.Checkpoint is { } saved ? JsonSerializer.Deserialize<RotationState>(saved.GetRawText())! : null;
        var columns = Order(lists, state);

        if (state is null)
        {
            if (!FieldKeyRotationRules.Allowed(sp))
            {
                throw new JobFailedException(FieldKeyRotationRules.VendorManaged);
            }

            // Only an approved request starts a rotation, and only once (FR-XM-32): a run queued any other way (the job centre) is refused.
            if (!await ApprovedOnceAsync(sp, job, cancellationToken).ConfigureAwait(false))
            {
                throw new JobFailedException(NotApproved);
            }

            var index = await TenantFieldKeys.IndexAsync(secrets, code, cancellationToken).ConfigureAwait(false);
            var to = index.Readable.Append(index.Current).Max() + 1;
            if (to > byte.MaxValue)
            {
                throw new JobFailedException("errors.keys.no_more_versions");
            }

            if (await secrets.GetAsync(TenantFieldKeys.Reference(code, to), cancellationToken).ConfigureAwait(false) is null)
            {
                await secrets.PutAsync(TenantFieldKeys.Reference(code, to), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), cancellationToken).ConfigureAwait(false);
            }

            await TenantFieldKeys.PutIndexAsync(secrets, code, new FieldKeyIndex(index.Current, [.. index.Readable.Append(to).Distinct().Order()]), cancellationToken).ConfigureAwait(false);
            state = new RotationState { Phase = "prepared", From = index.Current, To = to, At = clock.UtcNow, Columns = columns };
            await job.CommitChunkAsync(null, state, 1m, cancellationToken).ConfigureAwait(false);
        }

        if (state.Phase == "prepared")
        {
            await AcknowledgedAsync(job, connections, state.To, encrypting: false, settings, clock, cancellationToken).ConfigureAwait(false);
            var index = await TenantFieldKeys.IndexAsync(secrets, code, cancellationToken).ConfigureAwait(false);
            await TenantFieldKeys.PutIndexAsync(secrets, code, new FieldKeyIndex(state.To, [.. index.Readable.Append(state.To).Distinct().Order()]), cancellationToken).ConfigureAwait(false);
            sp.GetService<FieldKeyCache>()?.Forget(code);
            state.Phase = "switched";
            state.At = clock.UtcNow;
            state.SwitchedAt = state.At;
            await job.CommitChunkAsync((c, tx, ct) => EventAsync(c, tx, FieldKeyRotationNames.Switched, Severities.Warning, Details(state, job), clock, ct), state, 2m, cancellationToken)
                .ConfigureAwait(false);
        }

        if (state.Phase == "switched")
        {
            await AcknowledgedAsync(job, connections, state.To, encrypting: true, settings, clock, cancellationToken).ConfigureAwait(false);
            var encryptor = await TenantFieldKeys.LoadAsync(secrets, code, cancellationToken).ConfigureAwait(false);
            if (encryptor.Current != state.To)
            {
                throw new JobFailedException("errors.keys.index_changed");
            }

            while (state.Column < columns.Count)
            {
                var column = columns[state.Column];
                var target = await TargetAsync(connections, column, cancellationToken).ConfigureAwait(false);
                if (target is null)
                {
                    state.Column++;
                    state.After = null;
                    state.NotCovered.Add(column);
                    await job.CommitChunkAsync(null, state, Progress(state, columns.Count), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (neverChanged.Contains(column))
                {
                    // R-2158: every row would be refused, one by one; the count and the step to the next column commit together. A value whose seal is broken is counted here too.
                    state.KeptLocked += await CountAsync(connections, target.Value, state.To, cancellationToken).ConfigureAwait(false);
                    state.Column++;
                    state.After = null;
                    await job.CommitChunkAsync(null, state, Progress(state, columns.Count), cancellationToken).ConfigureAwait(false);
                    if (settings.AfterChunk is { } counted)
                    {
                        await counted(state.Column - 1, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                var rows = await ReadChunkAsync(connections, target.Value, state.To, state.After, settings.ChunkRows, cancellationToken).ConfigureAwait(false);
                if (rows.Count == 0)
                {
                    state.Column++;
                    state.After = null;
                    await job.CommitChunkAsync(null, state, Progress(state, columns.Count), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // The rows and the checkpoint (cursor and counts) commit together: a chunk's counts are saved exactly once.
                var chunk = state;
                await job.CommitChunkAsync(async (c, tx, ct) =>
                {
                    var npg = (NpgsqlTransaction)tx;
                    foreach (var (id, value) in rows)
                    {
                        byte[] plain;
                        try
                        {
                            plain = encryptor.Decrypt(value, column);
                        }
                        catch (CryptographicException)
                        {
                            chunk.KeptUnreadable++;
                            continue;
                        }

                        var sealedAgain = encryptor.Encrypt(plain, column);
                        CryptographicOperations.ZeroMemory(plain);
                        await npg.SaveAsync("field_key_row", ct).ConfigureAwait(false);
                        try
                        {
                            await IdentityDb.ExecuteAsync((NpgsqlConnection)c, npg, $"update {target.Value.Table} set {target.Value.Column} = $2 where id = $1 and {target.Value.Column} = $3", ct,
                                id, sealedAgain, value).ConfigureAwait(false);
                            await npg.ReleaseAsync("field_key_row", ct).ConfigureAwait(false);
                            chunk.Reencrypted++;
                        }
                        catch (PostgresException)
                        {
                            await npg.RollbackAsync("field_key_row", ct).ConfigureAwait(false);
                            chunk.KeptLocked++;
                        }
                    }

                    chunk.After = rows[^1].Id;
                }, state, Progress(state, columns.Count), cancellationToken).ConfigureAwait(false);
                if (settings.AfterChunk is { } after)
                {
                    await after(state.Column, cancellationToken).ConfigureAwait(false);
                }
            }

            state.Phase = "finished";
            state.At = clock.UtcNow;
            await job.CommitChunkAsync((c, tx, ct) => EventAsync(c, tx, FieldKeyRotationNames.Finished, Severities.Info, Details(state, job), clock, ct), state, 100m, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The job's state, kept as its checkpoint (saved in the same transaction as the chunk's rows) and read by the keys page.</summary>
    public sealed class RotationState
    {
        public string Phase { get; set; } = "prepared";

        public int From { get; set; }

        public int To { get; set; }

        public DateTimeOffset At { get; set; }

        /// <summary>When new values started to use the new version.</summary>
        public DateTimeOffset? SwitchedAt { get; set; }

        /// <summary>The columns in the order this rotation takes them, fixed when it starts, so a resumed run counts on in the same order whatever a new release registers.</summary>
        public List<string>? Columns { get; set; }

        public int Column { get; set; }

        public Guid? After { get; set; }

        public long Reencrypted { get; set; }

        /// <summary>
        /// Values left under an older version because their table refuses the change. For a column of <see cref="FieldKeyColumns.NeverChanged"/> every value of an older version counts here, also a
        /// damaged one: the count reads only the version, so it does not show whether the value still opens (review S1.81b-r1 L3).
        /// </summary>
        public long KeptLocked { get; set; }

        /// <summary>Values of the other columns that did not open with their column's purpose.</summary>
        public long KeptUnreadable { get; set; }

        public List<string> NotCovered { get; set; } = [];
    }

    public const string NotApproved = "errors.keys.rotation_not_approved";

    /// <summary>
    /// The columns in the order they are taken: by name, those whose rows never change last (R-2158). A rotation that has begun keeps its order (one begun before R-2158 the plain order by name),
    /// and a column registered since comes after it.
    /// </summary>
    internal static List<string> Order(IReadOnlyCollection<FieldKeyColumns> lists, RotationState? begun)
    {
        ArgumentNullException.ThrowIfNull(lists);
        var last = lists.SelectMany(m => m.NeverChanged).ToHashSet(StringComparer.Ordinal);
        var names = lists.SelectMany(m => m.Columns).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return begun is null ? [.. names.OrderBy(last.Contains)] : begun.Columns is { } kept ? [.. kept, .. names.Except(kept)] : names;
    }

    private static async Task<bool> ApprovedOnceAsync(IServiceProvider sp, IJobExecution job, CancellationToken ct)
    {
        if (!job.Parameters.TryGetProperty("request_id", out var r) || !Guid.TryParse(r.GetString(), out var requestId))
        {
            return false;
        }

        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, ct).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<bool>(c, null, """
            select exists (select 1 from iam.maker_checker_requests where id = $1 and action_type = $2 and status = 'approved' and decided_by is not null and decided_by <> requested_by)
               and not exists (select 1 from job.runs x join job.definitions d on d.id = x.definition_id
                               where d.code = $3 and x.id <> $4 and x.parameters ->> 'request_id' = $1::text and x.status in ('succeeded', 'running'))
            """, ct, requestId, FieldKeyRotationNames.Kind, FieldKeyRotationNames.Job, job.RunId).ConfigureAwait(false);
    }

    private static decimal Progress(RotationState s, int columns) => columns == 0 ? 99m : Math.Min(99m, 2m + (97m * s.Column / columns));

    /// <summary>Waits until every process seen recently reads (or encrypts with) <paramref name="version"/>; fails the attempt, naming them, after the timeout.</summary>
    private static async Task AcknowledgedAsync(IJobExecution job, ITenantConnectionProvider connections, int version, bool encrypting, FieldKeyRotationOptions settings, IClock clock,
        CancellationToken ct)
    {
        var deadline = clock.UtcNow + settings.AckTimeout;
        while (true)
        {
            var behind = await FieldKeyHosts.BehindAsync(connections.DataSource, version, encrypting, settings.HostWindow, ct).ConfigureAwait(false);
            if (behind.Count == 0)
            {
                return;
            }

            if (clock.UtcNow >= deadline)
            {
                await job.LogAsync("warning", $"field key version {version}: {(encrypting ? "not yet used" : "not yet readable")} by {string.Join(", ", behind.Take(20))}", ct).ConfigureAwait(false);
                throw new JobFailedException(FieldKeyRotationOptions.HostsNotReady);
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }

    private static JsonObject Details(RotationState s, IJobExecution job) => new()
    {
        ["request_id"] = job.Parameters.TryGetProperty("request_id", out var r) ? r.GetString() : null,
        ["run_id"] = job.RunId.ToString(),
        ["from_version"] = s.From,
        ["to_version"] = s.To,
        ["reencrypted"] = s.Reencrypted,
        ["kept_locked"] = s.KeptLocked,
        ["kept_unreadable"] = s.KeptUnreadable,
        ["columns_not_covered"] = new JsonArray([.. s.NotCovered.Select(n => (JsonNode?)n)]),
    };

    private static Task EventAsync(DbConnection c, DbTransaction tx, string type, string severity, JsonObject details, IClock clock, CancellationToken ct) =>
        AuditDb.AppendSecurityEventAsync((NpgsqlConnection)c, (NpgsqlTransaction)tx, new SecurityEventRecord(clock.UtcNow, type, null, "iam.field_keys", severity, details,
            ControlPlane.Provisioning.BaselineSeed.SystemUserId), ct);

    /// <summary>The quoted table and column of a registered name when the column exists as bytea in a table with an id; else null (named in the report).</summary>
    private static async Task<(string Table, string Column)?> TargetAsync(ITenantConnectionProvider connections, string name, CancellationToken ct)
    {
        var parts = name.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(connections.DataSource, ct).ConfigureAwait(false);
        var ok = await IdentityDb.ScalarAsync<bool>(c, null, """
            select exists (select 1 from information_schema.columns where table_schema = $1 and table_name = $2 and column_name = $3 and data_type = 'bytea')
               and exists (select 1 from information_schema.columns where table_schema = $1 and table_name = $2 and column_name = 'id' and data_type = 'uuid')
            """, ct, parts[0], parts[1], parts[2]).ConfigureAwait(false);
        return ok ? (Quote(parts[0]) + "." + Quote(parts[1]), Quote(parts[2])) : null;
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>The longest one count may take, in seconds: one reading of the whole table, which may hold many millions of rows.</summary>
    private const int CountSeconds = 1800;

    /// <summary>
    /// How many rows of the column hold a field ciphertext of a version other than <paramref name="to"/>. Every customer connection carries the server's own limit for a statement
    /// (<c>Tenancy:StatementTimeoutSeconds</c>, 30 by default), and the shorter limit wins, so the count raises it for its own transaction only (review S1.81b-r1 L1).
    /// </summary>
    internal static async Task<long> CountAsync(ITenantConnectionProvider connections, (string Table, string Column) target, int to, CancellationToken ct)
    {
        await using var c = await IdentityDb.OpenAsync(connections.DataSource, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, $"set local statement_timeout = '{CountSeconds}s'", ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, tx, $"select count(*) from {target.Table} where {OlderVersion(target.Column)}", to);
        command.CommandTimeout = CountSeconds + 30; // the server's limit comes first and names itself
        var rows = (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return rows;
    }

    private static string OlderVersion(string column) => $"{column} is not null and length({column}) >= 30 and get_byte({column}, 0) = 1 and get_byte({column}, 1) <> $1";

    /// <summary>The next rows of the column whose value is a field ciphertext of a version other than <paramref name="to"/>, by id.</summary>
    private static async Task<List<(Guid Id, byte[] Value)>> ReadChunkAsync(ITenantConnectionProvider connections, (string Table, string Column) target, int to, Guid? after,
        int chunkRows, CancellationToken ct)
    {
        await using var c = await IdentityDb.OpenAsync(connections.DataSource, ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, $"""
            select id, {target.Column} from {target.Table}
            where {OlderVersion(target.Column)}
              and ($2::uuid is null or id > $2)
            order by id limit {chunkRows}
            """, to, after);
        var rows = new List<(Guid, byte[])>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add((reader.GetGuid(0), reader.GetFieldValue<byte[]>(1)));
        }

        return rows;
    }
}
