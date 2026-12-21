using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Erp.Kernel.Application.Itg;

namespace Erp.Kernel.Infrastructure.Itg.Webhooks;

/// <summary>What one send of a webhook came to: the HTTP status the receiver answered, or the reason it did not (a localization key, never an exception text).</summary>
public sealed record WebhookSendResult(int? HttpStatus, string? ErrorKey, int DurationMs)
{
    public bool Delivered => HttpStatus is >= 200 and < 300;
}

/// <summary>The outbound call of a webhook; the real one is <see cref="HttpWebhookTransport"/>, tests use a recording double.</summary>
public interface IWebhookTransport
{
    Task<WebhookSendResult> SendAsync(Uri url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken cancellationToken);
}

/// <summary>
/// The real transport (R-1519): HTTPS only, the name is resolved here and every address it gives must be public (checked again when the connection is made, so a
/// name that changes its answer between the check and the connection reaches nothing private), no redirect is followed, ten seconds at most. The answer's body is
/// never read or kept: a receiver cannot send text into the log.
/// </summary>
public sealed class HttpWebhookTransport : IWebhookTransport
{
    public const string BlockedAddress = "errors.webhook.address_not_public";
    public const string Unreachable = "errors.webhook.unreachable";
    public const string TimedOut = "errors.webhook.timed_out";

    private static readonly SocketsHttpHandler Handler = new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0 || addresses.Any(a => !WebhookRules.IsPublic(a)))
            {
                throw new HttpRequestException(BlockedAddress);
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                if (socket.RemoteEndPoint is IPEndPoint remote && !WebhookRules.IsPublic(remote.Address))
                {
                    throw new HttpRequestException(BlockedAddress);
                }

                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    private static readonly HttpClient Client = new(Handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<WebhookSendResult> SendAsync(Uri url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(headers);
        var clock = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return new WebhookSendResult((int)response.StatusCode, null, (int)clock.ElapsedMilliseconds);
        }
        catch (HttpRequestException e) when (e.Message == BlockedAddress)
        {
            return new WebhookSendResult(null, BlockedAddress, (int)clock.ElapsedMilliseconds);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookSendResult(null, TimedOut, (int)clock.ElapsedMilliseconds);
        }
        catch (Exception e) when (e is HttpRequestException or SocketException or IOException)
        {
            return new WebhookSendResult(null, Unreachable, (int)clock.ElapsedMilliseconds);
        }
    }
}
