using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Erp.Kernel.Infrastructure.Notifications.Email;

/// <summary>Whether a mail server answers and accepts the sign-in (S1.74d, FR-ADM-INT-03). No message is sent.</summary>
public interface IMailServerCheck
{
    Task<bool> ReachableAsync(MailServer server, CancellationToken cancellationToken);
}

/// <summary>Connects and signs in exactly as <see cref="SmtpEmailTransport"/> does, then leaves.</summary>
public sealed class SmtpServerCheck : IMailServerCheck
{
    public async Task<bool> ReachableAsync(MailServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        using var client = new SmtpClient { Timeout = 30_000 };
        try
        {
            await client.ConnectAsync(server.Host, server.Port, MailServerResolver.Socket(server.Security), cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(server.Username))
            {
                await client.AuthenticateAsync(server.Username, server.Password ?? string.Empty, cancellationToken).ConfigureAwait(false);
            }

            await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is SmtpCommandException or SmtpProtocolException or IOException or SocketException or ServiceNotConnectedException or AuthenticationException or SslHandshakeException or TimeoutException)
        {
            return false;
        }
    }
}
