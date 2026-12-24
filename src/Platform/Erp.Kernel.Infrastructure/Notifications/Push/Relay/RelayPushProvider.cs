using System.Security.Cryptography;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;

namespace Erp.Kernel.Infrastructure.Notifications.Push.Relay;

/// <summary>
/// The relay adapter of <see cref="IPushProvider"/> (slice S1.77b item 7; FR-KRN-NTF-09; R-1090 to R-1093): an on-premises installation, which never holds the
/// vendor's Firebase key, hands each push message to the vendor's relay, signed with the installation's own key and carrying its licence by that key. Exactly the
/// five fields of R-717 are sent (<see cref="PushRelayClientRules.Prepare"/>); the phone's token is an FCM token, so the adapter's <see cref="Code"/> is
/// <c>fcm</c> (R-1090) and the tokens already registered keep working when an installation switches between direct sending and the relay.
/// <para>Failure is quiet and honest (slice ruling 4): a relay that cannot be reached trips the breaker of <see cref="ConnectorBreakers"/> (key per relay, S1.53b), messages
/// stay queued under the S1.61b retry rules, and the state word reaches the system health screen (<see cref="InstallationKeyStore.SetStatusAsync"/>). A key the
/// relay says is revoked stops all sending until a new key is registered by a person (review S1.77 H1; handoff S1.77a): the adapter never registers by itself.
/// Neither the token nor a reply text is ever put in an exception or a log.</para>
/// </summary>
public sealed class RelayPushProvider(PushRelayClientOptions options, InstallationKeyStore keys, IClock clock, ConnectorBreakers breakers, HttpMessageHandler? handler = null)
    : IPushProvider, IDisposable
{
    /// <summary>How often the key is read again from the secret store, so a rotated-in key is used within minutes.</summary>
    public static readonly TimeSpan KeyCheck = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }, disposeHandler: handler is null)
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private readonly object _gate = new();
    private InstallationKey? _key;
    private DateTimeOffset _keyReadAt;
    private string? _revokedKeyId;
    private string? _lastHealth;

    /// <summary>R-1090: the tokens are FCM tokens whichever way they travel.</summary>
    public string Code => FcmPushProvider.ProviderCode;

    /// <summary>The state word this process last wrote (for tests).</summary>
    public string? LastHealth => _lastHealth;

    public async Task<PushDelivery> SendAsync(PushMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var prepared = PushRelayClientRules.Prepare(message, message.NotificationId ?? Guid.CreateVersion7(clock.UtcNow));
        if (prepared.Message is not { } relayMessage)
        {
            return PushDelivery.InvalidToken; // the relay would refuse it: nothing leaves the installation
        }

        var key = await KeyAsync(cancellationToken).ConfigureAwait(false);
        if (key is null || !key.IsActive)
        {
            await NoteAsync(PushRelayClientHealth.NotRegistered, null, null, cancellationToken).ConfigureAwait(false);
            return PushDelivery.Retry; // no key the relay accepted yet: the message waits
        }

        if (string.Equals(_revokedKeyId, key.KeyId, StringComparison.Ordinal))
        {
            return PushDelivery.Retry; // the relay refused this key: not asked again until a person registers another
        }

        if (!breakers.MayTry(options.BreakerKey, BreakerPolicy.Default, out var trial))
        {
            return PushDelivery.Busy; // paused: no call goes out and the message loses no try (S1.76c, R-1813)
        }

        PushRelayReply? reply;
        try
        {
            var body = PushRelayClientRules.SendBody(relayMessage);
            using var signing = key.Open();
            using var request = PushRelayHttp.Build(options, PushRelayProtocol.SendPath, body, key.KeyId, signing, clock.UtcNow.ToUnixTimeSeconds(), PushRelayHttp.NewNonce());
            reply = await PushRelayHttp.SendAsync(_http, request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            breakers.NoVerdict(options.BreakerKey, trial); // an error before or around the call says nothing about the relay: the next caller makes the trial
            throw;
        }

        if (reply is null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                breakers.NoVerdict(options.BreakerKey, trial);
                return PushDelivery.Retry;
            }

            breakers.Failed(options.BreakerKey, BreakerPolicy.Default, "relay not reached");
            await NoteAsync(PushRelayClientHealth.Unreachable, key.KeyId, null, cancellationToken).ConfigureAwait(false);
            return PushDelivery.Retry;
        }

        var (error, problems) = PushRelayClientRules.ReadProblem(reply.Text);
        var verdict = PushRelayClientRules.Read(reply.Status, error, PushRelayClientRules.ReadOutcome(reply.Text), problems);
        if (verdict.Reached)
        {
            breakers.Succeeded(options.BreakerKey);
        }
        else
        {
            breakers.Failed(options.BreakerKey, BreakerPolicy.Default, "unexpected answer " + reply.Status);
        }

        if (verdict.Health == PushRelayClientHealth.KeyRevoked)
        {
            _revokedKeyId = key.KeyId;
        }

        await NoteAsync(verdict.Health, key.KeyId, error, cancellationToken).ConfigureAwait(false);
        return verdict.Delivery;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The key from the secret store, read again every <see cref="KeyCheck"/>; a different key id clears the revoked mark (a person registered a new key).</summary>
    private async Task<InstallationKey?> KeyAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        lock (_gate)
        {
            if (_key is not null && now - _keyReadAt < KeyCheck)
            {
                return _key;
            }
        }

        var key = await keys.GetAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            _key = key;
            _keyReadAt = now;
            if (key is null || !string.Equals(_revokedKeyId, key.KeyId, StringComparison.Ordinal))
            {
                _revokedKeyId = null;
            }
        }

        return key;
    }

    /// <summary>Writes the state word when it changed (or the last write is old), so the health screen never costs a secret-store write per message.</summary>
    private async Task NoteAsync(string health, string? keyId, string? error, CancellationToken ct)
    {
        if (string.Equals(_lastHealth, health, StringComparison.Ordinal) && _lastNoteAt is { } at && clock.UtcNow - at < TimeSpan.FromMinutes(5))
        {
            return;
        }

        try
        {
            await keys.SetStatusAsync(health, clock.UtcNow, keyId, null, error, ct).ConfigureAwait(false);
            _lastHealth = health;
            _lastNoteAt = clock.UtcNow;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            // The state is a convenience for the health screen; a secret store that cannot be written never stops a push message.
        }
    }

    private DateTimeOffset? _lastNoteAt;
}
