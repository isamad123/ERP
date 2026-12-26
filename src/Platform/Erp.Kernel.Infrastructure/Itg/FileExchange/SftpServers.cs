using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Erp.Kernel.Infrastructure.Itg.FileExchange;

/// <summary>An SFTP server and its sign-in. <see cref="Fingerprint"/> is the only host key accepted; <see cref="Auth"/> is <c>password</c> or <c>key</c>. The credential never leaves this process.</summary>
public sealed record SftpServer(Guid ConnectorId, string Host, int Port, string Username, string Fingerprint, string Auth, string Credential)
{
    public string BreakerKey => $"sftp:{Host.ToLowerInvariant()}:{Port}";

    public override string ToString() => "SFTP server"; // a record would print the credential
}

/// <summary>What an operator or the connector manager may see of an SFTP server.</summary>
public sealed record SftpServerView(Guid Id, string Code, string Name, string Status, string? Host, int? Port, string? Username, string? Fingerprint, string? Auth, bool HasCredential, bool SetByOperator);

/// <summary>
/// The SFTP servers of a customer: rows of <c>itg.connectors</c>, kind <c>sftp</c> (R-2070). A row is honoured only as the operator's command last wrote it (<c>updated_by</c> the system user, the rule of
/// CR-062 for mail), and its credential is only ever read from the reference made of this customer's code and the row's id. So no change through the API can send a stored credential to another server or
/// make the worker read another secret.
/// </summary>
public sealed class SftpServers(ISecretStore secrets)
{
    public const string Kind = "sftp";

    public static string CredentialReference(string tenantCode, Guid connectorId) => $"tenants/{tenantCode}/sftp/{connectorId:N}";

    /// <summary>The server, or null when the row is not one, is switched off, was changed by anyone but the operator, or has no credential.</summary>
    public async Task<SftpServer?> ResolveAsync(NpgsqlConnection c, string tenantCode, Guid connectorId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantCode);
        var view = (await ListAsync(c, null, ct).ConfigureAwait(false)).SingleOrDefault(v => v.Id == connectorId);
        if (view is not { Status: "active", SetByOperator: true, Host: { } host, Port: { } port, Username: { } user, Fingerprint: { } fingerprint, Auth: { } auth, HasCredential: true })
        {
            return null;
        }

        var credential = await secrets.GetAsync(CredentialReference(tenantCode, connectorId), ct).ConfigureAwait(false);
        if ((await ListAsync(c, null, ct).ConfigureAwait(false)).SingleOrDefault(v => v.Id == connectorId) != view)
        {
            return null; // the operator changed the server between the two readings: the credential may be the new server's
        }

        return string.IsNullOrEmpty(credential) ? null : new SftpServer(connectorId, host, port, user, fingerprint, auth, credential);
    }

    internal static Task<List<SftpServerView>> ListAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CancellationToken ct) => ApiClientService.ReadAsync(c, tx, """
        select id, code, coalesce(name_i18n ->> 'en', code), status, config::text, credentials_ref is not null, updated_by = $1 from itg.connectors where kind = 'sftp' order by lower(code)
        """, r =>
        {
            using var doc = JsonDocument.Parse(r.GetString(4));
            var e = doc.RootElement;
            string? Text(string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return new SftpServerView(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), Text("host"), e.ValueKind == JsonValueKind.Object && e.TryGetProperty("port", out var p) && p.TryGetInt32(out var n) ? n : null,
                Text("username"), Text("fingerprint"), Text("auth"), r.GetBoolean(5), r.GetBoolean(6));
        }, ct, BaselineSeed.SystemUserId);
}

/// <summary>
/// The operator's commands for a customer's SFTP servers (docs/runbooks/file-exchange.md): address, user, host-key fingerprint and credential are always set together, so a stored credential belongs to
/// exactly the server it was given for. Every change is in the customer's audit log, without the credential.
/// </summary>
public sealed class SftpSetup(ControlPlaneOptions options, ISecretStore secrets, IClock clock, MigrationSet migrations)
{
    public async Task<Guid> SetAsync(string tenantCode, string code, string name, string host, int port, string username, string fingerprint, string auth, string credential, string operatorEmail, CancellationToken ct)
    {
        var key = (code ?? string.Empty).Trim();
        if (key.Length is 0 or > 40 || !key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
        {
            throw new ArgumentException("The code is 1 to 40 letters, digits, - or _.", nameof(code));
        }

        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100)
        {
            throw new ArgumentException("The name is 1 to 100 characters.", nameof(name));
        }

        var address = (host ?? string.Empty).Trim();
        if (Uri.CheckHostName(address) == UriHostNameType.Unknown)
        {
            throw new ArgumentException("The host is a name or an address, without a scheme, a user or a path.", nameof(host));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentException("The port must be between 1 and 65535.", nameof(port));
        }

        if (string.IsNullOrWhiteSpace(username) || username.Any(char.IsControl))
        {
            throw new ArgumentException("The user name is missing.", nameof(username));
        }

        var pinned = FileExchangeRules.Fingerprint(fingerprint) ?? throw new ArgumentException("The fingerprint is the server's SHA-256 host key fingerprint, as 'ssh-keygen -l' prints it (SHA256:...).", nameof(fingerprint));
        if (auth is not ("password" or "key"))
        {
            throw new ArgumentException("The sign-in is by password or key.", nameof(auth));
        }

        if (string.IsNullOrEmpty(credential))
        {
            throw new ArgumentException("The password or private key is missing.", nameof(credential));
        }

        if (auth == "key")
        {
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(credential));
                using var file = new PrivateKeyFile(stream);
            }
            catch (Exception e) when (e is SshException or InvalidOperationException or FormatException or NotSupportedException)
            {
                throw new ArgumentException("The private key cannot be read: give an OpenSSH or PEM key without a passphrase.", nameof(credential));
            }
        }

        await using var c = await OpenAsync(tenantCode, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('itg.connectors.sftp'))", ct).ConfigureAwait(false);
        var existing = (await ApiClientService.ReadAsync(c, tx, "select id, kind from itg.connectors where lower(code) = lower($1) for update", r => (Id: r.GetGuid(0), Kind: r.GetString(1)), ct, key).ConfigureAwait(false)).SingleOrDefault();
        if (existing.Kind is not (null or SftpServers.Kind))
        {
            throw new InvalidOperationException($"The code {key} belongs to another connector.");
        }

        var id = existing.Kind is null ? Guid.CreateVersion7(now) : existing.Id;
        var reference = SftpServers.CredentialReference(tenantCode, id);
        var config = new JsonObject { ["host"] = address, ["port"] = port, ["username"] = username.Trim(), ["fingerprint"] = pinned, ["auth"] = auth };

        // The row is switched off and committed before the new credential is stored: at no moment does the old address stand beside the new credential, or the new address beside the old one.
        if (existing.Kind is not null)
        {
            await IdentityDb.ExecuteAsync(c, tx, "update itg.connectors set status = 'disabled', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1", ct, id, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        await secrets.PutAsync(reference, credential, ct).ConfigureAwait(false);
        await using var save = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, save, """
            insert into itg.connectors as t (id, code, name_i18n, kind, provider, config, credentials_ref, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'sftp', 'sftp', $4, $5, 'active', $6, $7, $6, $7)
            on conflict (id) do update set name_i18n = excluded.name_i18n, provider = 'sftp', config = excluded.config, credentials_ref = excluded.credentials_ref, status = 'active', is_active = true,
                updated_at = excluded.updated_at, updated_by = excluded.updated_by, row_version = t.row_version + 1
            """, ct, id, key, new JsonPayload(new JsonObject { ["en"] = name.Trim(), ["ur"] = name.Trim() }.ToJsonString()), new JsonPayload(config.ToJsonString()), reference, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        var changes = new JsonArray();
        foreach (var (field, value) in config)
        {
            changes.Add(new JsonObject { ["field"] = "config." + field, ["after"] = value?.DeepClone() });
        }

        changes.Add(new JsonObject { ["field"] = "credential_stored", ["after"] = true });
        await AuditAsync(c, save, id, "update", changes, operatorEmail, now, ct).ConfigureAwait(false);
        await save.CommitAsync(ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Switches a server off and empties its stored credential; its exchanges fail until it is set again. False when there is none by this code.</summary>
    public async Task<bool> ClearAsync(string tenantCode, string code, string operatorEmail, CancellationToken ct)
    {
        await using var c = await OpenAsync(tenantCode, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = await IdentityDb.ScalarAsync<Guid?>(c, tx, """
            update itg.connectors set status = 'disabled', credentials_ref = null, updated_at = $2, updated_by = $3, row_version = row_version + 1 where lower(code) = lower($1) and kind = 'sftp' returning id
            """, ct, code, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        if (id is not { } done)
        {
            return false;
        }

        await AuditAsync(c, tx, done, "status", [new JsonObject { ["field"] = "status", ["after"] = "disabled" }, new JsonObject { ["field"] = "credential_stored", ["after"] = false }], operatorEmail, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await secrets.PutAsync(SftpServers.CredentialReference(tenantCode, done), string.Empty, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<SftpServerView>> ListAsync(string tenantCode, CancellationToken ct)
    {
        await using var c = await OpenAsync(tenantCode, ct).ConfigureAwait(false);
        return await SftpServers.ListAsync(c, null, ct).ConfigureAwait(false);
    }

    private static Task<int> AuditAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, string action, JsonArray changes, string operatorEmail, DateTimeOffset now, CancellationToken ct)
    {
        changes.Add(new JsonObject { ["field"] = "operator", ["after"] = operatorEmail });
        return AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, null, ActorKinds.System, "itg.connectors", id, null, action, changes, null, null, null, AuditSources.System, BaselineSeed.SystemUserId)], ct);
    }

    private async Task<NpgsqlConnection> OpenAsync(string tenantCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantCode);
        var host = await TenantHosts.PrimaryAsync(options, tenantCode, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Customer {tenantCode} is not registered.");
        var tenant = await new TenantDirectory(options).FindByHostAsync(host, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Customer {tenantCode} has no database yet.");
        return await new TenantProvisioner(options, secrets, clock, migrations).OpenTenantAsync(tenant, TenantLogins.Owner, ct).ConfigureAwait(false);
    }
}

/// <summary>Opens a folder on an SFTP server. A contract of its own so a check and a run use the same connection code.</summary>
public interface ISftpTransport
{
    Task<IExchangeFolder> OpenAsync(SftpServer server, string folder, CancellationToken cancellationToken);
}

/// <summary>The SFTP adapter (SSH.NET, MIT, R-1520). The host key must be the pinned one; it is compared before any credential is sent.</summary>
public sealed class SftpTransport : ISftpTransport
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<IExchangeFolder> OpenAsync(SftpServer server, string folder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (FileExchangeRules.Folder(folder) is not { } clean)
        {
            throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);
        }

        var owned = new List<IDisposable>();
        SftpClient? client = null;
        try
        {
            AuthenticationMethod method;
            if (server.Auth == "key")
            {
                var stream = new MemoryStream(Encoding.UTF8.GetBytes(server.Credential));
                owned.Add(stream);
                var key = new PrivateKeyFile(stream);
                owned.Add(key);
                var byKey = new PrivateKeyAuthenticationMethod(server.Username, key);
                owned.Add(byKey);
                method = byKey;
            }
            else
            {
                var byPassword = new PasswordAuthenticationMethod(server.Username, server.Credential);
                owned.Add(byPassword);
                method = byPassword;
            }

            client = new SftpClient(new ConnectionInfo(server.Host, server.Port, server.Username, method) { Timeout = Timeout }) { OperationTimeout = Timeout };
            var wrongKey = false;
            client.HostKeyReceived += (_, e) =>
            {
                e.CanTrust = string.Equals(FileExchangeRules.Fingerprint(e.FingerPrintSHA256), server.Fingerprint, StringComparison.Ordinal);
                wrongKey = !e.CanTrust;
            };
            try
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (wrongKey)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.HostKeyChanged); // the server answered, so this is no outage: a person must look
            }

            var path = client.WorkingDirectory.TrimEnd('/') + (clean.Length == 0 ? string.Empty : "/" + clean);
            var opened = new Folder(client, owned, path.Length == 0 ? "/" : path);
            client = null;
            owned = [];
            return opened;
        }
        catch (Exception e) when (Translate(e, cancellationToken) is { } fault)
        {
            throw fault;
        }
        finally
        {
            client?.Dispose();
            owned.ForEach(d => d.Dispose());
        }
    }

    /// <summary>The localization key of a failure; null for one that is not the server's (it is then thrown as it is).</summary>
    private static FileExchangeFaultException? Translate(Exception e, CancellationToken ct) => e switch
    {
        SshAuthenticationException => new FileExchangeFaultException(FileExchangeFaultException.SignInRefused),
        SftpPathNotFoundException => new FileExchangeFaultException(FileExchangeFaultException.FolderMissing),
        SshConnectionException or SshOperationTimeoutException or SocketException or TimeoutException => new FileExchangeFaultException(FileExchangeFaultException.ServerUnreachable, unreachable: true),
        OperationCanceledException when !ct.IsCancellationRequested => new FileExchangeFaultException(FileExchangeFaultException.ServerUnreachable, unreachable: true),
        SshException or IOException => new FileExchangeFaultException(FileExchangeFaultException.Refused),
        _ => null,
    };

    private sealed class Folder(SftpClient client, List<IDisposable> owned, string path) : IExchangeFolder
    {
        public ValueTask DisposeAsync()
        {
            client.Dispose();
            owned.ForEach(d => d.Dispose());
            return ValueTask.CompletedTask;
        }

        public Task<IReadOnlyList<ExchangeEntry>> ListAsync(CancellationToken cancellationToken) => Guarded<IReadOnlyList<ExchangeEntry>>(async () =>
        {
            var list = new List<ExchangeEntry>();
            await foreach (var file in client.ListDirectoryAsync(path, cancellationToken).ConfigureAwait(false))
            {
                if (file.IsRegularFile && FileExchangeRules.IsSegment(file.Name))
                {
                    list.Add(new ExchangeEntry(file.Name, file.Length, file.LastWriteTimeUtc));
                }
            }

            return list;
        }, cancellationToken);

        public Task PrepareArchiveAsync(CancellationToken cancellationToken) => Guarded(() => ArchiveFolderAsync(cancellationToken), cancellationToken);

        public Task<ExchangeEntry> RenameAsync(string name, string newName, CancellationToken cancellationToken) => Guarded(async () =>
        {
            if (!await client.ExistsAsync(At(name), cancellationToken).ConfigureAwait(false))
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
            }

            try
            {
                await client.RenameFileAsync(At(name), At(newName), cancellationToken).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging); // another exchange or its sender was faster
            }

            return await EntryAsync(newName, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

        public Task<byte[]> ReadAsync(ExchangeEntry entry, long maxBytes, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (entry.Size > maxBytes)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileTooLarge);
            }

            byte[] content;
            await using (var stream = await client.OpenAsync(At(entry.Name), FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false))
            {
                content = await FileContents.ReadAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
            }

            return await EntryAsync(entry.Name, cancellationToken).ConfigureAwait(false) == entry && content.LongLength == entry.Size ? content : throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
        }, cancellationToken);

        private async Task<ExchangeEntry> EntryAsync(string name, CancellationToken ct)
        {
            var file = await client.GetAttributesAsync(At(name), ct).ConfigureAwait(false);
            return new ExchangeEntry(name, file.Size, file.LastWriteTimeUtc);
        }

        private async Task<string> ArchiveFolderAsync(CancellationToken ct)
        {
            var archive = At(FileExchangeRules.ArchiveFolder);
            if (!await client.ExistsAsync(archive, ct).ConfigureAwait(false))
            {
                await client.CreateDirectoryAsync(archive, ct).ConfigureAwait(false);
            }

            return archive;
        }

        public Task ArchiveAsync(ExchangeEntry entry, string archiveName, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(entry);
            var archive = await ArchiveFolderAsync(cancellationToken).ConfigureAwait(false);
            if (await EntryAsync(entry.Name, cancellationToken).ConfigureAwait(false) != entry)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
            }

            await client.RenameFileAsync(At(entry.Name), archive + "/" + Plain(archiveName), cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

        public Task DeliverAsync(string name, byte[] content, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(content);
            var target = At(name);
            if (await client.ExistsAsync(target, cancellationToken).ConfigureAwait(false))
            {
                var there = await client.GetAttributesAsync(target, cancellationToken).ConfigureAwait(false);
                return there.Size == content.LongLength ? true : throw new FileExchangeFaultException(FileExchangeFaultException.Refused);
            }

            using (var stream = new MemoryStream(content, writable: false))
            {
                await client.UploadFileAsync(stream, target + ".part", true, null, cancellationToken).ConfigureAwait(false);
            }

            await client.RenameFileAsync(target + ".part", target, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

        private string At(string name) => (path == "/" ? string.Empty : path) + "/" + Plain(name);

        private static string Plain(string name) => FileExchangeRules.IsSegment(name) ? name : throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);

        private static async Task<T> Guarded<T>(Func<Task<T>> action, CancellationToken ct)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception e) when (Translate(e, ct) is { } fault)
            {
                throw fault;
            }
        }
    }
}
