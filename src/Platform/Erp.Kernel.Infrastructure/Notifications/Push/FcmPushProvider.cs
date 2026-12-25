using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Sync;

namespace Erp.Kernel.Infrastructure.Notifications.Push;

/// <summary>
/// Settings of the Firebase Cloud Messaging adapter (R-716, R-772, R-777): the Firebase project, the secret-store reference of its service-account key, and
/// Google's addresses and OAuth scope. Every value is a host setting with no default (NFR-21: product code names no outside address; an installation that
/// sets nothing reaches nothing): <c>Push:Fcm:ProjectId</c>, <c>Push:Fcm:CredentialRef</c>, <c>Push:Fcm:TokenEndpoint</c>, <c>Push:Fcm:ApiBaseAddress</c>,
/// <c>Push:Fcm:Scope</c> (values in docs/runbooks/mobile-api.md). The key itself is never in a setting or the repository: it is put into the secret store
/// through the secure credential process. The assertion is only ever sent to <see cref="TokenEndpoint"/>; a <c>token_uri</c> in the key file is not followed.
/// </summary>
public sealed record FcmOptions(string ProjectId, string CredentialRef, Uri TokenEndpoint, Uri ApiBaseAddress, string Scope)
{
    public Uri SendEndpoint => new(ApiBaseAddress, $"v1/projects/{Uri.EscapeDataString(ProjectId)}/messages:send");

    /// <summary>The adapter's settings, or null when any is missing or an address is not an absolute https address (no FCM adapter is registered then).</summary>
    public static FcmOptions? From(string? projectId, string? credentialRef, string? tokenEndpoint, string? apiBaseAddress, string? scope) =>
        string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(credentialRef) || string.IsNullOrWhiteSpace(scope)
            || Https(tokenEndpoint) is not { } token || Https(apiBaseAddress) is not { } api
            ? null
            : new FcmOptions(projectId.Trim(), credentialRef.Trim(), token, new Uri(api.ToString().TrimEnd('/') + "/"), scope.Trim());

    /// <summary>The adapter's settings from a host's configuration (<c>Push:Fcm:*</c>), or null.</summary>
    public static FcmOptions? From(Microsoft.Extensions.Configuration.IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return From(config["Push:Fcm:ProjectId"], config["Push:Fcm:CredentialRef"], config["Push:Fcm:TokenEndpoint"], config["Push:Fcm:ApiBaseAddress"], config["Push:Fcm:Scope"]);
    }

    private static Uri? Https(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.Query) ? uri : null;
}

/// <summary>
/// The Firebase Cloud Messaging adapter of <see cref="IPushProvider"/> (FR-KRN-NTF-08; R-716; the server half of S1.65's push, built with S1.77a because the relay
/// sends through it, R-777): HTTP v1 <c>messages:send</c> with an OAuth access token minted from the service-account key in the secret store (RS256 assertion).
/// The message is data only, exactly the three R-717 values the app reads (<c>titleKey</c>, <c>link</c>, <c>language</c>): the phone makes the alert text from
/// its own catalogue. Answers: 200 delivered; <c>UNREGISTERED</c> unregistered; <c>INVALID_ARGUMENT</c> and <c>SENDER_ID_MISMATCH</c> a token that is not
/// valid for this project; everything else (quota, unavailable, internal, a refused or expired access token, a network failure) is tried again later. Neither
/// the token nor the provider's reply text is ever put in an exception or a log (the reply can quote the token).
/// </summary>
public sealed class FcmPushProvider(FcmOptions options, ISecretStore secrets, IClock clock, HttpMessageHandler? handler = null) : IPushProvider, IDisposable
{
    public const string ProviderCode = "fcm";

    /// <summary>How often the key is read again from the secret store, so a rotated key is used within minutes (ruling 6: rotation with an overlap window).</summary>
    public static readonly TimeSpan CredentialCheck = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, disposeHandler: handler is null)
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AccessToken? _token;

    private sealed record AccessToken(string Value, DateTimeOffset ExpiresAt, DateTimeOffset MintedAt, byte[] CredentialHash);

    public string Code => ProviderCode;

    public async Task<PushDelivery> SendAsync(PushMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var token = await TokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return PushDelivery.Retry; // no usable key in the secret store: nothing is sent, the message waits
        }

        var data = new JsonObject { ["titleKey"] = message.TitleKey, ["language"] = message.Language };
        if (message.Link is { } link)
        {
            data["link"] = link;
        }

        var body = new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["token"] = message.Token,
                ["data"] = data,
                ["android"] = new JsonObject { ["priority"] = "HIGH" },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, options.SendEndpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return PushDelivery.Retry;
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return PushDelivery.Delivered;
            }

            var code = await ErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized || code == "THIRD_PARTY_AUTH_ERROR")
            {
                _token = null; // the access token was refused: mint a new one (and read the key again) next time
            }

            return Map(response.StatusCode, code);
        }
    }

    /// <summary>S1.74d (FR-ADM-INT-03): whether the stored key still gets an access token from the provider; nothing is sent.</summary>
    public async Task<bool> CanSignInAsync(CancellationToken cancellationToken) => await TokenAsync(cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// The provider's answer for an error status and FCM error code (pure; tested on its own). Only FCM's own error codes end a token: a 404 without one (a wrong
    /// address, a proxy's page) is tried again, so a misconfiguration never ends every phone's token (review S1.77 L4).
    /// </summary>
    public static PushDelivery Map(HttpStatusCode status, string? fcmErrorCode) => fcmErrorCode switch
    {
        "UNREGISTERED" => PushDelivery.Unregistered,
        "INVALID_ARGUMENT" or "SENDER_ID_MISMATCH" => PushDelivery.InvalidToken,
        "QUOTA_EXCEEDED" => PushDelivery.Busy, // S1.76c (R-1813): the sending limit is reached; it says nothing about this message
        _ when status == HttpStatusCode.TooManyRequests => PushDelivery.Busy,
        _ => PushDelivery.Retry,
    };

    /// <summary>The <c>errorCode</c> of the FCM error detail, else the error's <c>status</c>; only these fixed words are read from the reply.</summary>
    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (text.Length is 0 or > 64 * 1024 || JsonNode.Parse(text) is not JsonObject { } root || root["error"] is not JsonObject error)
            {
                return null;
            }

            if (error["details"] is JsonArray details)
            {
                foreach (var detail in details.OfType<JsonObject>())
                {
                    if (detail["errorCode"] is JsonValue v && v.TryGetValue<string>(out var errorCode) && IsWord(errorCode))
                    {
                        return errorCode;
                    }
                }
            }

            return error["status"] is JsonValue s && s.TryGetValue<string>(out var status) && IsWord(status) ? status : null;
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or InvalidOperationException)
        {
            return null;
        }

        static bool IsWord(string value) => value.Length is > 0 and <= 40 && value.All(ch => ch is (>= 'A' and <= 'Z') or '_');
    }

    /// <summary>A valid access token: the cached one while it has more than five minutes left and the key in the secret store is unchanged, else a new one.</summary>
    private async Task<AccessToken?> TokenAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (_token is { } cached && cached.ExpiresAt - now > TimeSpan.FromMinutes(5) && now - cached.MintedAt < CredentialCheck)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = clock.UtcNow;
            var credential = await secrets.GetAsync(options.CredentialRef, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(credential))
            {
                _token = null;
                return null;
            }

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(credential));
            if (_token is { } current && current.ExpiresAt - now > TimeSpan.FromMinutes(5) && current.CredentialHash.AsSpan().SequenceEqual(hash))
            {
                _token = current with { MintedAt = now }; // the same key: keep the token, check the key again later
                return _token;
            }

            _token = await MintAsync(credential, hash, now, cancellationToken).ConfigureAwait(false);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AccessToken?> MintAsync(string credential, byte[] hash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string assertion;
        try
        {
            assertion = Assertion(credential, now, options);
        }
        catch (Exception e) when (e is JsonException or CryptographicException or ArgumentException or InvalidDataException)
        {
            return null; // a key that cannot be read is treated like no key; the message is tried again later
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
                new KeyValuePair<string, string>("assertion", assertion),
            ]),
        };
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject;
            var value = answer?["access_token"] is JsonValue t && t.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
            var seconds = answer?["expires_in"] is JsonValue e && e.TryGetValue<int>(out var n) && n > 0 ? n : 0;
            return value is null || seconds == 0 ? null : new AccessToken(value, now.AddSeconds(seconds), now, hash);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The signed JWT assertion of the service account (RS256): issuer the account's e-mail, audience the configured token endpoint, one hour.</summary>
    internal static string Assertion(string credentialJson, DateTimeOffset now, FcmOptions options)
    {
        var key = JsonNode.Parse(credentialJson) as JsonObject ?? throw new InvalidDataException("The FCM key is not a JSON object.");
        var email = key["client_email"]?.GetValue<string>() ?? throw new InvalidDataException("The FCM key has no client_email.");
        var pem = key["private_key"]?.GetValue<string>() ?? throw new InvalidDataException("The FCM key has no private_key.");
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT" };
        if (key["private_key_id"] is JsonValue kid && kid.TryGetValue<string>(out var keyId))
        {
            header["kid"] = keyId;
        }

        var issued = now.ToUnixTimeSeconds();
        var claims = new JsonObject
        {
            ["iss"] = email,
            ["scope"] = options.Scope,
            ["aud"] = options.TokenEndpoint.ToString(),
            ["iat"] = issued,
            ["exp"] = issued + 3600,
        };
        var signingInput = Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
