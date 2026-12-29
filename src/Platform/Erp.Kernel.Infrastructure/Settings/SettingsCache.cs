using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Settings;

/// <summary>Options of the settings cache: <c>Settings:RefreshMilliseconds</c> (default 1000; 0 checks on every read).</summary>
public sealed record SettingsCacheOptions(TimeSpan RefreshInterval);

/// <summary>
/// Where the settings cache reads a customer's snapshot and user values (S1.52b, CR-130 d; R-523, review S1.52 finding 1): a pool of its own beside the customer's
/// pool, so a reload never needs a connection of the pool whose connections the reads waiting for it hold. A data source without one is used as it is.
/// </summary>
public interface ISettingsReloadSource
{
    DbDataSource ReloadSourceOf(DbDataSource dataSource);
}

/// <summary>
/// One customer's settings and flags as last loaded: definitions, every value except user values (loaded per user on first
/// use), flags and overrides, with the change counters they were read at.
/// </summary>
public sealed class SettingsSnapshot
{
    public required long SettingsVersion { get; init; }

    public required long FlagsVersion { get; init; }

    public required IReadOnlyDictionary<string, SettingRow> Definitions { get; init; }

    /// <summary>Pack, tenant, company and role values by setting key.</summary>
    public required ILookup<string, SettingValueRow> Values { get; init; }

    public required IReadOnlyDictionary<string, FlagRow> Flags { get; init; }

    public required ILookup<string, FlagOverrideRow> Overrides { get; init; }

    /// <summary>
    /// The classes administrators gave to fields (FR-ADM-SEC-05; slice S1.74a): in force rows of <c>cfg.field_classifications</c>, whose changes raise the settings
    /// counter, so every host applies a new class within one refresh interval.
    /// </summary>
    public required Erp.BuildingBlocks.Application.Security.FieldClassOverlay FieldClasses { get; init; }

    /// <summary>User values by user, filled on first use; dropped with the snapshot when anything changes.</summary>
    public ConcurrentDictionary<Guid, ILookup<string, SettingValueRow>> Users { get; } = new();
}

/// <summary>
/// The settings cache of a host (FR-KRN-SET-06; slice S1.09 ruling Q13 option A). Each customer's snapshot is used as it is
/// until the refresh interval has passed; then the counters in cfg.config_versions are read (one indexed one-row read) and
/// the snapshot is reloaded only when one moved. Database triggers raise the counters on every change, from any host or
/// path, so a change is in force everywhere within about one interval; the host that made it drops its snapshot at once.
/// Counters and values are read in one repeatable-read transaction, so a snapshot never mixes two versions. Only reads
/// that arrive cost anything; timing uses <see cref="TimeProvider"/> (machine time, not business time). While one read reloads, the
/// others keep the snapshot they have (with an interval), so a reload never makes a read wait while it holds a connection (S1.52, R-523); the reload itself
/// reads through the customer's companion pool (<see cref="ISettingsReloadSource"/>, S1.52b), so reads without a snapshot that wait for it cannot starve it.
/// </summary>
public sealed class SettingsCache(SettingsCacheOptions options, TimeProvider time, Erp.BuildingBlocks.Application.Security.FieldCopies copies, ISettingsReloadSource? reloadSource = null)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How long past its refresh interval a snapshot may still be served while another read reloads it (S1.52, R-523).</summary>
    public static readonly TimeSpan MaxStaleWhileReloading = TimeSpan.FromSeconds(30);

    public async Task<SettingsSnapshot> GetAsync(string tenantCode, DbDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var entry = _entries.GetOrAdd(tenantCode, _ => new Entry());
        var now = time.GetTimestamp();
        if (entry.Current is { } fresh && time.GetElapsedTime(Interlocked.Read(ref entry.CheckedAt), now) < options.RefreshInterval && options.RefreshInterval > TimeSpan.Zero)
        {
            return fresh;
        }

        // While one read reloads the snapshot, the others serve the snapshot they have instead of queueing behind it (S1.52 load test, R-523): a read made
        // inside a transaction holds one pooled connection and the reload needs another, so at a peak (twenty device pushes at once) every connection of
        // the customer's pool was held by a transaction waiting for the gate while the reload waited for a connection, until the pool's timeout failed them.
        // A snapshot older than the interval by the length of one reload is still "in force within about one interval"; it is served so for at most
        // MaxStaleWhileReloading past its interval (review S1.52 finding 9: reloads that keep failing never make it older). Only with an interval: 0 (the
        // tests) keeps every read strict. Without a snapshot (a host's first read of a customer, or right after this host changed a value) reads still wait
        // for the load; the load reads through the companion pool (S1.52b, CR-130 d), so the connections the waiting reads hold are never the ones it needs.
        if (!await entry.Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            if (entry.Current is { } stale && options.RefreshInterval > TimeSpan.Zero
                && time.GetElapsedTime(Interlocked.Read(ref entry.CheckedAt), now) < options.RefreshInterval + MaxStaleWhileReloading)
            {
                return stale;
            }

            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            // A change on this host after this point (Invalidate) must not be undone by what this load reads.
            var generation = Interlocked.Read(ref entry.Generation);
            await using var c = await IdentityDb.OpenAsync(ReloadSource(dataSource), cancellationToken).ConfigureAwait(false);
            if (entry.Current is { } current)
            {
                var (settings, flags) = await SettingsStore.VersionsAsync(c, null, cancellationToken).ConfigureAwait(false);
                if (settings == current.SettingsVersion && flags == current.FlagsVersion)
                {
                    Interlocked.Exchange(ref entry.CheckedAt, now);
                    return current;
                }
            }

            var loaded = await LoadAsync(c, cancellationToken).ConfigureAwait(false);
            if (Interlocked.Read(ref entry.Generation) == generation)
            {
                entry.Current = loaded;
                Interlocked.Exchange(ref entry.CheckedAt, now);
            }

            // Otherwise this host changed a value while the load ran: the load may predate the change, so it serves only this
            // read and the next read loads again (S1.09a review finding 5).
            return loaded;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>Drops the customer's snapshot (the host that changed a value sees it at once).</summary>
    public void Invalidate(string tenantCode)
    {
        if (_entries.TryGetValue(tenantCode, out var entry))
        {
            Interlocked.Increment(ref entry.Generation);
            entry.Current = null;
        }
    }

    /// <summary>The user's values in the snapshot, read on first use (through the companion pool, like a reload).</summary>
    public async Task<ILookup<string, SettingValueRow>> UserValuesAsync(SettingsSnapshot snapshot, DbDataSource dataSource, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(dataSource);
        if (snapshot.Users.TryGetValue(userId, out var cached))
        {
            return cached;
        }

        await using var c = await IdentityDb.OpenAsync(ReloadSource(dataSource), cancellationToken).ConfigureAwait(false);
        var values = (await SettingsStore.UserValuesAsync(c, null, userId, cancellationToken).ConfigureAwait(false)).ToLookup(v => v.Key, StringComparer.Ordinal);
        return snapshot.Users.GetOrAdd(userId, values);
    }

    private DbDataSource ReloadSource(DbDataSource dataSource) => reloadSource?.ReloadSourceOf(dataSource) ?? dataSource;

    private async Task<SettingsSnapshot> LoadAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var (settings, flags) = await SettingsStore.VersionsAsync(c, tx, ct).ConfigureAwait(false);
        var snapshot = new SettingsSnapshot
        {
            SettingsVersion = settings,
            FlagsVersion = flags,
            Definitions = await SettingsStore.DefinitionsAsync(c, tx, null, ct).ConfigureAwait(false),
            Values = (await SettingsStore.ValuesAsync(c, tx, null, null, [], null, ct, allCompanies: true, allRoles: true).ConfigureAwait(false)).ToLookup(v => v.Key, StringComparer.Ordinal),
            Flags = await SettingsStore.FlagsAsync(c, tx, ct).ConfigureAwait(false),
            Overrides = (await SettingsStore.FlagOverridesAsync(c, tx, null, ct).ConfigureAwait(false)).ToLookup(o => o.Key, StringComparer.Ordinal),
            FieldClasses = (await FieldClassesAsync(c, tx, ct).ConfigureAwait(false)).With(copies), // R-3202
        };
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return snapshot;
    }

    private static async Task<Erp.BuildingBlocks.Application.Security.FieldClassOverlay> FieldClassesAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        var classes = new Dictionary<(string Resource, string Key), string>();
        await using var command = new NpgsqlCommand("select resource_type, field_key, field_class from cfg.field_classifications where ended_at is null", c, tx);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            classes[(reader.GetString(0), reader.GetString(1))] = reader.GetString(2);
        }

        return new Erp.BuildingBlocks.Application.Security.FieldClassOverlay(classes);
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public volatile SettingsSnapshot? Current;

        public long CheckedAt;

        /// <summary>Raised by every <see cref="Invalidate"/>; a load stores its snapshot only if it did not move meanwhile.</summary>
        public long Generation;
    }
}
