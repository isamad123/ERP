using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

namespace Erp.Kernel.Infrastructure.Notifications.Push.Relay;

/// <summary>What a registration or a presentation of the licence came to: the state word, the relay's answer and the key it was done with. Never a key or a licence text.</summary>
public sealed record PushRelayRegistration(string Health, int? Status, string? Error, string KeyId, string Fingerprint, int LicenceVersion, bool Reached, bool Accepted = false);

/// <summary>The relay state as the status command and the health screen show it.</summary>
public sealed record PushRelayStatusView(bool Configured, string Health, DateTimeOffset? Since, DateTimeOffset? CheckedAt, string? KeyId, string? Fingerprint, string? KeyState,
    int? LicenceVersion, string? Error, bool NeedsPerson);

/// <summary>The part of the relay client the licence refresh uses (S1.77b, R-1094); a test puts a recording double in its place.</summary>
public interface IPushRelayClient
{
    /// <summary>The installation presents its licence to the relay with its registered key (the licence refresh calls it every time; R-1094). It never makes a key and never replaces one.</summary>
    Task<PushRelayRegistration> PresentLicenceAsync(string licenceFile, CancellationToken cancellationToken);
}

/// <summary>
/// Registration of the installation key at the relay (slice S1.77b item 8; R-1094 to R-1096). <see cref="PresentLicenceAsync"/> is what the licence refresh does with
/// the key already registered: it shows the relay the licence in force (the relay stops sending for a licence it has not seen for 7 days, review S1.77 M1) and
/// <b>never registers a new key and never re-registers after the relay said <c>key_revoked</c></b> (review S1.77 H1, handoff S1.77a): a new key registers with
/// the licence alone only through a window the vendor opens on the console, and only a person starts it with <see cref="RegisterAsync"/>
/// (<c>push relay register [--new-key]</c>).
/// </summary>
public sealed class PushRelayRegistrar(PushRelayClientOptions options, InstallationKeyStore keys, IClock clock, HttpMessageHandler? handler = null) : IPushRelayClient, IDisposable
{
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }, disposeHandler: handler is null)
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async Task<PushRelayRegistration> PresentLicenceAsync(string licenceFile, CancellationToken cancellationToken)
    {
        var key = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var version = LicenceVersion(licenceFile);
        if (key is null || !key.IsActive)
        {
            await keys.SetStatusAsync(PushRelayClientHealth.NotRegistered, clock.UtcNow, key?.KeyId, version, null, cancellationToken).ConfigureAwait(false);
            return new PushRelayRegistration(PushRelayClientHealth.NotRegistered, null, null, key?.KeyId ?? string.Empty, key?.Fingerprint() ?? string.Empty, version, false);
        }

        return await CallAsync(licenceFile, key, replaces: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The operator's registration. With no key it makes one (kept pending until the relay accepts it, so a window pinned to its fingerprint stays valid) and registers
    /// it; with an accepted key it presents the licence again; with <paramref name="newKey"/> it makes a next key and registers it by rotation (endorsed by the
    /// current key) or, when the relay said the current key is revoked or there is none, with the licence alone through a registration window.
    /// </summary>
    public async Task<PushRelayRegistration> RegisterAsync(string licenceFile, bool newKey, CancellationToken cancellationToken)
    {
        var current = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        if (!newKey)
        {
            if (current is null)
            {
                current = InstallationKey.Generate();
                await keys.PutAsync(current, cancellationToken).ConfigureAwait(false); // kept before the call: a crash after the relay accepted it loses nothing
            }

            return await CallAsync(licenceFile, current, replaces: null, cancellationToken).ConfigureAwait(false);
        }

        var next = await keys.GetNextAsync(cancellationToken).ConfigureAwait(false) ?? InstallationKey.Generate();
        await keys.PutNextAsync(next, cancellationToken).ConfigureAwait(false);
        var status = await keys.StatusAsync(cancellationToken).ConfigureAwait(false);
        var currentUsable = current is { IsActive: true } && status?.Health != PushRelayClientHealth.KeyRevoked;
        var result = await CallAsync(licenceFile, next, currentUsable ? current : null, cancellationToken).ConfigureAwait(false);
        if (result.Accepted)
        {
            // The relay holds the new key (also when it refuses the licence with it, review S1.77b M1): it is the key now; the word says what is wrong with the licence.
            await keys.PromoteNextAsync(next, cancellationToken).ConfigureAwait(false);
            await keys.SetStatusAsync(result.Health, clock.UtcNow, next.KeyId, result.LicenceVersion, result.Error, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>The state as the status command and the health screen show it: the last recorded word, the keys' ids and fingerprint, whether a person must act.</summary>
    public async Task<PushRelayStatusView> StatusAsync(CancellationToken cancellationToken)
    {
        var key = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var status = await keys.StatusAsync(cancellationToken).ConfigureAwait(false);
        var health = key is null ? PushRelayClientHealth.NotRegistered : status?.Health ?? (key.IsActive ? PushRelayClientHealth.Ok : PushRelayClientHealth.NotRegistered);
        return new PushRelayStatusView(true, health, status?.Since, status?.CheckedAt, key?.KeyId, key?.TryFingerprint(), key?.State, status?.LicenceVersion, status?.Error,
            PushRelayClientHealth.NeedsPerson(health));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>One registration request: signed by <paramref name="key"/>, endorsed by <paramref name="replaces"/> when a current key hands the licence over.</summary>
    private async Task<PushRelayRegistration> CallAsync(string licenceFile, InstallationKey key, InstallationKey? replaces, CancellationToken ct)
    {
        var entitlement = SignedEntitlement.Parse(licenceFile);
        var version = entitlement.Payload.Version;
        var now = clock.UtcNow;
        var unix = now.ToUnixTimeSeconds();
        var nonce = PushRelayHttp.NewNonce();
        var publicKey = key.PublicKey();
        byte[]? endorsement = null;
        if (replaces is not null)
        {
            using var endorser = replaces.Open();
            endorsement = PushRelayProtocol.Sign(endorser, PushRelayProtocol.EndorsementToSign(entitlement.Payload.Tenant, key.KeyId, publicKey, unix, nonce));
        }

        var body = PushRelayClientRules.RegistrationBody(licenceFile, key.KeyId, publicKey, replaces?.KeyId, endorsement);
        using var signing = key.Open();
        using var request = PushRelayHttp.Build(options, PushRelayProtocol.RegisterPath, body, key.KeyId, signing, unix, nonce);
        var reply = await PushRelayHttp.SendAsync(_http, request, ct).ConfigureAwait(false);
        if (reply is null)
        {
            await keys.SetStatusAsync(PushRelayClientHealth.Unreachable, now, key.KeyId, version, null, ct).ConfigureAwait(false);
            return new PushRelayRegistration(PushRelayClientHealth.Unreachable, null, null, key.KeyId, key.Fingerprint(), version, false);
        }

        var (error, _) = PushRelayClientRules.ReadProblem(reply.Text);
        var health = PushRelayClientRules.ReadRegistration(reply.Status, error);
        var accepted = PushRelayClientRules.RegistrationAccepted(reply.Status, reply.Text, key.KeyId);
        if (accepted && !key.IsActive && replaces is null)
        {
            await keys.PutAsync(key with { State = InstallationKey.Active }, ct).ConfigureAwait(false); // the relay accepted the first key
        }

        // A licence that no longer carries the add-on (or has ended) is answered 403 with the key registered: the word says so; the key stays.
        await keys.SetStatusAsync(health, now, key.KeyId, version, error, ct).ConfigureAwait(false);
        return new PushRelayRegistration(health, reply.Status, error, key.KeyId, key.Fingerprint(), version, true, accepted);
    }

    private static int LicenceVersion(string licenceFile)
    {
        try
        {
            return SignedEntitlement.Parse(licenceFile).Payload.Version;
        }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or FormatException or InvalidOperationException)
        {
            return 0;
        }
    }
}
