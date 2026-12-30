using Erp.BuildingBlocks.Application.Tenancy;

namespace Erp.Kernel.Infrastructure.ControlPlane.Secrets;

/// <summary>
/// Where the credentials of a database server stand (slice X2, R-3340): the administrator's in the operator's own store, which only the operator program opens; the console's narrower
/// login (<see cref="Provisioning.ClusterConsoleLogin"/>) in the store of the hosts.
/// </summary>
public static class ClusterSecretRefs
{
    private const string Prefix = "cluster/";
    private const string AdministratorSuffix = "/admin";

    public static string Administrator(string clusterName) => Prefix + clusterName + AdministratorSuffix;

    public static string Console(string clusterName) => Prefix + clusterName + "/console";

    public static bool IsAdministrator(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return reference.StartsWith(Prefix, StringComparison.Ordinal) && reference.EndsWith(AdministratorSuffix, StringComparison.Ordinal);
    }

    /// <summary>The store, for a whole folder of it: the credentials of the database servers are no folder anybody counts or removes.</summary>
    internal static ISecretStore NotOfAServer(string folder, ISecretStore store) =>
        folder is not null && folder.StartsWith(Prefix, StringComparison.Ordinal) ? throw new InvalidOperationException("The credentials of a database server are not counted or removed as a folder.") : store;
}

/// <summary>The operator program's view: administrator credentials in the operator's store, everything else in the store of the hosts.</summary>
public sealed class OperatorSecretStore(ISecretStore hosts, ISecretStore operators) : ISecretStore
{
    public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => Of(reference).GetAsync(reference, cancellationToken);

    public Task PutAsync(string reference, string value, CancellationToken cancellationToken) => Of(reference).PutAsync(reference, value, cancellationToken);

    public Task RemoveFolderAsync(string folder, CancellationToken cancellationToken) => ClusterSecretRefs.NotOfAServer(folder, hosts).RemoveFolderAsync(folder, cancellationToken);

    public Task<int> CountFolderAsync(string folder, CancellationToken cancellationToken) => ClusterSecretRefs.NotOfAServer(folder, hosts).CountFolderAsync(folder, cancellationToken);

    private ISecretStore Of(string reference) => ClusterSecretRefs.IsAdministrator(reference) ? operators : hosts;
}

/// <summary>A host's view (API, worker): a server administrator's credential is never read and never written by a host.</summary>
public sealed class HostSecretStore(ISecretStore store) : ISecretStore
{
    public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) =>
        ClusterSecretRefs.IsAdministrator(reference) ? Task.FromResult<string?>(null) : store.GetAsync(reference, cancellationToken);

    public Task PutAsync(string reference, string value, CancellationToken cancellationToken) =>
        ClusterSecretRefs.IsAdministrator(reference)
            ? throw new InvalidOperationException("A server administrator's credential belongs to the operator's store (cluster add).")
            : store.PutAsync(reference, value, cancellationToken);

    public Task RemoveFolderAsync(string folder, CancellationToken cancellationToken) => ClusterSecretRefs.NotOfAServer(folder, store).RemoveFolderAsync(folder, cancellationToken);

    public Task<int> CountFolderAsync(string folder, CancellationToken cancellationToken) => ClusterSecretRefs.NotOfAServer(folder, store).CountFolderAsync(folder, cancellationToken);

    /// <summary>Whether the hosts' store still keeps an administrator's credential of an older release (the worker warns at start).</summary>
    public async Task<bool> HoldsAdministratorAsync(IEnumerable<string> references, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(references);
        foreach (var reference in references)
        {
            if (await store.GetAsync(reference, cancellationToken).ConfigureAwait(false) is not null)
            {
                return true;
            }
        }

        return false;
    }
}
