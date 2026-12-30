using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.Documents;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Platform;

/// <summary>Whose a store or a folder is.</summary>
public enum MarkState
{
    /// <summary>It carries this installation's mark.</summary>
    Own,

    /// <summary>It carries the mark of another installation.</summary>
    Foreign,

    /// <summary>It carries none.</summary>
    None,

    /// <summary>It carries none and already holds files, so nobody but a person can say whose it is (answered by <see cref="InstallationMark.EnsureAsync"/> only).</summary>
    Unclaimed,
}

/// <summary>
/// The mark of an installation in the places it keeps customers' data outside the databases: the file store, the backup folder, the exchange folder (G19, R-3721). Two installations may have customers with the same
/// code, and a customer's files are found by the code alone; the mark says whose store it is. A deletion asks for it and stops when it is another's or missing. <c>migrate</c> and <c>installation mark</c> write it where
/// there is none and nothing is kept yet; into a place that already holds files, or over another mark, only a named person puts it (<c>installation mark --take-over yes</c>).
/// </summary>
public static class InstallationMark
{
    /// <summary>The name of the mark; it stands beside the customers' folders, never in one.</summary>
    public const string Key = "erp-installation.json";

    /// <summary>
    /// What tells one installation from another: the database server itself and the name of the control database on it. Databases restored into a new server are therefore another installation. A server that was copied
    /// whole (an image of the machine, a copy of the server's data folder) is not told apart: such a copy gets a bucket and folders of its own before its first start (<c>docs/runbooks/customer-leaves.md</c>).
    /// </summary>
    public static async Task<string> IdAsync(NpgsqlConnection control, CancellationToken ct) => (await Sql.ScalarAsync<string>(control, null, """
        select encode(sha256(convert_to('erp installation ' || (select system_identifier from pg_control_system())::text || ' ' || current_database(), 'UTF8')), 'hex')
        """, ct).ConfigureAwait(false))!;

    /// <summary>A folder as the store the mark is written to.</summary>
    public static IFileStore Folder(string path) => Directory.Exists(path) ? new LocalFolderFileStore(path) : throw new DirectoryNotFoundException($"The folder {path} is not there."); // a share that is not mounted takes no mark

    public static async Task<MarkState> StateAsync(IFileStore store, string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (await store.GetAsync(Key, ct).ConfigureAwait(false) is not { Length: > 0 } mark)
        {
            return MarkState.None;
        }

        try
        {
            return JsonNode.Parse(mark) is JsonObject o && (string?)o["installation"] == id ? MarkState.Own : MarkState.Foreign;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return MarkState.Foreign; // nobody can say whose it is
        }
    }

    /// <summary>Whether a folder already holds any file beside the mark.</summary>
    public static bool HoldsFiles(string path) => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any(f => Path.GetRelativePath(path, f) != Key);

    /// <summary>
    /// Writes the mark where there is none and nothing is kept (<paramref name="holdsFiles"/>), and anywhere when <paramref name="takeOver"/> says so. Answers what stood there before; without
    /// <paramref name="takeOver"/> a <see cref="MarkState.Foreign"/> or <see cref="MarkState.Unclaimed"/> place stays as it is.
    /// </summary>
    public static async Task<MarkState> EnsureAsync(IFileStore store, Func<CancellationToken, Task<bool>> holdsFiles, string id, DateTimeOffset now, bool takeOver, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(holdsFiles);
        var state = await StateAsync(store, id, ct).ConfigureAwait(false);
        if (state == MarkState.None && await holdsFiles(ct).ConfigureAwait(false))
        {
            state = MarkState.Unclaimed;
        }

        if (state == MarkState.None || state is MarkState.Foreign or MarkState.Unclaimed && takeOver)
        {
            await store.PutAsync(Key, Encoding.UTF8.GetBytes(new JsonObject { ["installation"] = id, ["marked_at"] = now.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture) }.ToJsonString()), ct).ConfigureAwait(false);
        }

        return state;
    }
}
