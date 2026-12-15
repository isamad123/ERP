using System.Security.Cryptography;
using Erp.Kernel.Application.ControlPlane.PushRelay;

namespace Erp.Kernel.Infrastructure.Notifications.Push.Relay;

/// <summary>What one call to the relay came back with; the body text is kept only for the two fixed things read from it (<see cref="PushRelayClientRules"/>).</summary>
public sealed record PushRelayReply(int Status, string? Text, string? RetryAfter);

/// <summary>
/// One signed request to the relay (slice S1.77b item 7; R-1090): the four protocol headers and the body, signed with <see cref="PushRelayProtocol"/>, the same
/// code the relay verifies with. A network failure or time-out is <c>null</c>, never an exception that could carry a token.
/// </summary>
public static class PushRelayHttp
{
    /// <summary>A one-use nonce: 18 random bytes as base64url (24 characters).</summary>
    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>The headers and body of a request signed by <paramref name="key"/> for <paramref name="keyId"/> at <paramref name="unixSeconds"/>.</summary>
    public static HttpRequestMessage Build(PushRelayClientOptions options, string path, byte[] body, string keyId, ECDsa key, long unixSeconds, string nonce)
    {
        ArgumentNullException.ThrowIfNull(options);
        var signature = PushRelayProtocol.Sign(key, PushRelayProtocol.StringToSign("POST", path, keyId, unixSeconds, nonce, body));
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseAddress, path.TrimStart('/')))
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation(PushRelayProtocol.KeyHeader, keyId);
        request.Headers.TryAddWithoutValidation(PushRelayProtocol.TimeHeader, unixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(PushRelayProtocol.NonceHeader, nonce);
        request.Headers.TryAddWithoutValidation(PushRelayProtocol.SignatureHeader, Convert.ToBase64String(signature));
        return request;
    }

    /// <summary>Sends the request and reads the answer (at most 16 KB of it); null when the relay was not reached.</summary>
    public static async Task<PushRelayReply?> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var text = response.Content.Headers.ContentLength is > 16 * 1024 ? null : await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var retry = response.Headers.RetryAfter?.Delta is { } delta ? ((int)Math.Ceiling(delta.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return new PushRelayReply((int)response.StatusCode, text, retry);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
