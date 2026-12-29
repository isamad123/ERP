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
}

/// <summary>
/// The mark of an installation in the places it keeps customers' data outside the databases: the file store, the backup folder, the exchange folder (G19, R-3721). Two installations may have customers with the same
/// code, and a customer's files are found by the code alone; the mark says whose store it is. A deletion asks for it and stops when it is another's or missing. <c>migrate</c> and <c>installation mark</c> write it where
/// there is none; only a named person puts it over another one (<c>installation mark --take-over yes</c>).
/// </summary>
public static class InstallationMark
{
    /// <summary>The name of the mark; it stands beside the customers' folders, never in one.</summary>
    public const string Key = "erp-installation.json";

    /// <summary>
    /// What tells one installation from another: the database server itself, which no backup carries along, and the name of the control database on it. A copy of the whole installation on another machine is therefore
    /// another installation, even with the same settings.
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

    /// <summary>Writes the mark where there is none, or over another one when <paramref name="takeOver"/> says so. Answers what stood there before.</summary>
    public static async Task<MarkState> EnsureAsync(IFileStore store, string id, DateTimeOffset now, bool takeOver, CancellationToken ct)
    {
        var state = await StateAsync(store, id, ct).ConfigureAwait(false);
        if (state == MarkState.None || state == MarkState.Foreign && takeOver)
        {
            await store.PutAsync(Key, Encoding.UTF8.GetBytes(new JsonObject { ["installation"] = id, ["marked_at"] = now.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture) }.ToJsonString()), ct).ConfigureAwait(false);
        }

        return state;
    }
}
