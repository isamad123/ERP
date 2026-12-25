using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.Kernel.Contracts.Notifications;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.FileExchange;

/// <summary>
/// The one way to a folder, shared or on a server, for the runs and the health check: a test or sandbox copy reaches nothing but its allow-list (<see cref="IOutboundGuard"/>), a server that keeps failing
/// is paused (<see cref="ConnectorBreakers"/>), and only "not reached" counts as a failure of the server.
/// </summary>
public sealed class FolderOpener(SharedFolders shared, SftpServers servers, ISftpTransport sftp, IOutboundGuard guard, ConnectorBreakers breakers, ITenantContext tenant)
{
    public const string FolderChannelAddress = "shared-folder";

    public async Task<IExchangeFolder> OpenAsync(NpgsqlConnection c, string transport, Guid? connectorId, string folder, CancellationToken ct)
    {
        if (transport == "folder")
        {
            return guard.MayReach(OutboundChannels.File, FolderChannelAddress) ? shared.Open(folder) : throw new FileExchangeFaultException(FileExchangeFaultException.BlockedInCopy);
        }

        var server = connectorId is { } id ? await servers.ResolveAsync(c, tenant.TenantCode, id, ct).ConfigureAwait(false) : null;
        if (server is null)
        {
            throw new FileExchangeFaultException(FileExchangeFaultException.ServerNotSet);
        }

        if (!guard.MayReach(OutboundChannels.File, server.Host))
        {
            throw new FileExchangeFaultException(FileExchangeFaultException.BlockedInCopy);
        }

        if (!breakers.MayTry(server.BreakerKey, BreakerPolicy.Default, out var trial))
        {
            throw new FileExchangeFaultException(FileExchangeFaultException.ServerPaused, unreachable: true);
        }

        try
        {
            var opened = await sftp.OpenAsync(server, folder, ct).ConfigureAwait(false);
            breakers.Succeeded(server.BreakerKey);
            return opened;
        }
        catch (FileExchangeFaultException e) when (e.Unreachable)
        {
            breakers.Failed(server.BreakerKey, BreakerPolicy.Default, e.ErrorKey);
            throw;
        }
        catch (FileExchangeFaultException)
        {
            breakers.Succeeded(server.BreakerKey); // it answered
            throw;
        }
        catch
        {
            breakers.NoVerdict(server.BreakerKey, trial);
            throw;
        }
    }
}
