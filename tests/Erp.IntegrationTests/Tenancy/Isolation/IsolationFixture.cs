using System.Globalization;
using System.Text;
using Erp.CodeGen.Emit;
using Erp.IntegrationTests.Infrastructure;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// Two fresh customers (A and B) of their own, served by the real API pipeline (S1.04), so the suite cannot disturb or
/// be disturbed by the S1.03 tests. Rows are written straight into each customer database with
/// <see cref="RowFactory"/>, one minimal valid row (and the rows it references) per call.
/// </summary>
public sealed class IsolationFixture : IAsyncLifetime
{
    /// <summary>Production host-cache default (30 s, <c>ApiHost</c>): the suite probes the cached look-up path (S1.04 review finding 4).</summary>
    public TenancyFixture Tenancy { get; } = new() { HostCacheSeconds = 30 };

    public string CodeA => Tenancy.CodeA;

    public string CodeB => Tenancy.CodeB;

    public string HostA => TenancyFixture.HostOf(CodeA);

    public string HostB => TenancyFixture.HostOf(CodeB);

    private readonly Dictionary<string, (int Next, object? Company)> _seedState = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyDictionary<string, object?>> _seeded = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _seedLock = new(1, 1);

    public async ValueTask InitializeAsync()
    {
        await Tenancy.InitializeAsync();

        // Slice S1.61a: both customers hold the mobile licence (the D-24 add-on mobile.apps), so the device endpoints exist and are probed (S1.63c: also the
        // segregation-of-duties add-on iam.sod). Set before the
        // first request: the suite's hosts cache a customer's entitlements for 30 seconds.
        foreach (var code in new[] { CodeA, CodeB })
        {
            await Tenancy.SetClaimAsync(code, "addons", new System.Text.Json.Nodes.JsonArray("mobile.apps", "iam.sod"), CancellationToken.None); // S1.63c: and segregation of duties

            // S1.94 (R-2980): a change of the whole customer that waits for a second person needs somebody who could decide it, else it is refused at once.
            await using var connection = await OpenAdminAsync(code, CancellationToken.None);
            await using var second = new NpgsqlCommand("""
                with person as (
                    insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                    values (gen_random_uuid(), 'second.administrator', 'second.administrator@probe.test', 'Second administrator', 'en', 'Asia/Karachi', false, 'active', now(), $1, now(), $1) returning id)
                insert into iam.user_roles (id, user_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), person.id, r.id, 'isolation suite', current_date - 1, now(), $1, now(), $1 from person, iam.roles r where r.code = 'tenant_admin' and not r.is_deleted
                """, connection);
            second.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
            await second.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _seedLock.Dispose();
        await Tenancy.DisposeAsync();
    }

    public static ExpectedTable Table(string fullName) =>
        MigratedDatabases.Catalog.Tables.SingleOrDefault(t => t.Database == "tenant" && t.FullName == fullName)
        ?? throw new InvalidOperationException($"{fullName} is not a customer-database table in the generated catalogue.");

    /// <summary>A superuser connection to one customer database (test set-up and inspection only, never the API's path).</summary>
    public async Task<NpgsqlConnection> OpenAdminAsync(string code, CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(Tenancy.AdminConnectionString) { Database = TenantLogins.DatabaseName(code), Pooling = false };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>
    /// The row of <paramref name="table"/> seeded for this customer, written on first use and then shared by the
    /// endpoints of that table (they only read or update it). <see cref="Forget"/> after the row was deleted.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, object?>> RowAsync(string code, ExpectedTable table, CancellationToken cancellationToken)
    {
        var key = code + ":" + table.FullName;
        if (_seeded.TryGetValue(key, out var row))
        {
            return row;
        }

        row = await SeedAsync(code, table, cancellationToken);
        _seeded[key] = row;
        return row;
    }

    /// <summary>Tables whose generated reads answer a row to its person only (design key <c>own_only</c>, G34): the seeded row is the caller's of the probe, so the positive control finds it.</summary>
    private static readonly Dictionary<string, IReadOnlyDictionary<string, object?>> OfTheCaller = new(StringComparer.Ordinal)
    {
        ["ntf.in_app_items"] = new Dictionary<string, object?> { ["user_id"] = BaselineSeed.SystemUserId },
        ["cfg.form_drafts"] = new Dictionary<string, object?> { ["user_id"] = BaselineSeed.SystemUserId },
    };

    public void Forget(string code, ExpectedTable table) => _seeded.Remove(code + ":" + table.FullName);

    /// <summary>
    /// Writes one committed row of <paramref name="table"/> into the customer's database and returns its values. All rows
    /// of one customer share one company and one running value counter, so codes never repeat. Fixed-length codes
    /// (two or three letters) can still wrap around and meet an earlier one, and unique keys over optional columns
    /// (nulls not distinct) meet the earlier row; such a set-up clash is retried with fresh values and the next allowed
    /// enum values (never an isolation result).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, object?>> SeedAsync(string code, ExpectedTable table, CancellationToken cancellationToken)
    {
        await _seedLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAdminAsync(code, cancellationToken);
            for (var attempt = 1; ; attempt++)
            {
                var (next, company) = _seedState.GetValueOrDefault(code, (0, null));
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                var factory = new RowFactory(connection, transaction, MigratedDatabases.Catalog, next, company, enumChoice: attempt - 1);
                try
                {
                    var row = await factory.InsertAsync(table, OfTheCaller.GetValueOrDefault(table.FullName), cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    _seedState[code] = (factory.LastValue + 1, factory.CompanyId);
                    return row;
                }
                catch (PostgresException e) when (attempt < 6 && (e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation
                    || (attempt > 1 && e.SqlState == PostgresErrorCodes.CheckViolation)))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    _seedState[code] = (factory.LastValue + 1 + 997, company);
                }
            }
        }
        finally
        {
            _seedLock.Release();
        }
    }

    /// <summary>
    /// Row count and an MD5 of every row of every table in the customer's database. Two equal fingerprints mean nothing
    /// in that database was inserted, changed or deleted in between.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> FingerprintAsync(string code, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAdminAsync(code, cancellationToken);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("""
            select format('%I.%I', n.nspname, c.relname)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where c.relkind in ('r', 'p') and not c.relispartition and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg_toast%'
            order by 1
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var sql = new StringBuilder();
        foreach (var table in tables)
        {
            if (sql.Length > 0)
            {
                sql.Append(" union all ");
            }

            // Names come from pg_class, quoted by format('%I'); there are no values in this text.
            sql.Append(CultureInfo.InvariantCulture, $"select '{table.Replace("'", "''", StringComparison.Ordinal)}', count(*)::text || ':' || coalesce(md5(string_agg(x::text, '|' order by x::text)), '') from {table} x");
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
#pragma warning disable CA2100 // identifiers from the database catalogue, see above
        await using var command = new NpgsqlCommand(sql.ToString(), connection);
#pragma warning restore CA2100
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            result[rows.GetString(0)] = rows.GetString(1);
        }

        return result;
    }

    /// <summary>
    /// The uuid values among <paramref name="values"/> that are stored anywhere (any uuid column of any table) in the
    /// customer's own database. A value the customer itself stored is its own data, even when it was copied from
    /// another customer's request body by the probe.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> StoredInAsync(string code, IReadOnlyCollection<Guid> values, CancellationToken cancellationToken)
    {
        var found = new HashSet<Guid>();
        if (values.Count == 0)
        {
            return found;
        }

        await using var connection = await OpenAdminAsync(code, cancellationToken);
        var columns = new List<(string Table, string Column)>();
        await using (var list = new NpgsqlCommand("""
            select format('%I.%I', c.table_schema, c.table_name), format('%I', c.column_name)
            from information_schema.columns c join information_schema.tables t on t.table_schema = c.table_schema and t.table_name = c.table_name
            where c.data_type = 'uuid' and t.table_type = 'BASE TABLE' and c.table_schema not in ('pg_catalog', 'information_schema')
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        // Identifiers come from the database catalogue (quoted by format('%I')); the values are one array parameter.
        var sql = string.Join(" union ", columns.Select(c => $"select {c.Column} from {c.Table} where {c.Column} = any(@v)"));
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter("v", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = values.ToArray() });
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            found.Add(rows.GetGuid(0));
        }

        return found;
    }

    /// <summary>The tables whose fingerprint differs.</summary>
    public static IReadOnlyList<string> Changed(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after) =>
        [.. before.Keys.Union(after.Keys).Where(t => !before.TryGetValue(t, out var b) || !after.TryGetValue(t, out var a) || a != b).Order(StringComparer.Ordinal)];
}

[CollectionDefinition(Name)]
public sealed class IsolationGroup : ICollectionFixture<IsolationFixture>
{
    public const string Name = "Tenant isolation suite (S1.04)";
}
