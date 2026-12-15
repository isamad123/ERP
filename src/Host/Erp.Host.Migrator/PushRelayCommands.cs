using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.Notifications.Push.Relay;

namespace Erp.Host.Migrator;

/// <summary>
/// Operator commands of the push relay on an on-premises installation (slice S1.77b item 8; R-1094 to R-1096): <c>push relay register --tenant &lt;code&gt;
/// [--new-key yes]</c> and <c>push relay status</c>. They run on the installation's own server with its secret store, like <c>licence refresh</c> (host-only: no
/// platform user, no vendor access; the vendor side of a registration is the registration window on the console, review S1.77 H1). The settings are the same as the
/// hosts' (<c>Push__Relay__BaseAddress</c>, <c>Push__Relay__KeyRef</c>). The output names state words, key ids and the key's fingerprint, never a key, token or licence.
/// </summary>
internal static class PushRelayCommands
{
    public static async Task<int> RunAsync(string command, TextWriter output, Func<string, string> option, Func<string, string?> optionalOption, ControlPlaneOptions controlPlane,
        ISecretStore secrets, IClock clock, CancellationToken ct)
    {
        var options = PushRelayClientOptions.From(Env("Push__Relay__BaseAddress"), Env("Push__Relay__KeyRef"))
            ?? throw new InvalidOperationException("Push__Relay__BaseAddress (an https address with no path) and Push__Relay__KeyRef must be set (docs/runbooks/push-relay.md).");
        using var registrar = new PushRelayRegistrar(options, new InstallationKeyStore(options, secrets), clock);
        if (command == "push relay status")
        {
            var status = await registrar.StatusAsync(ct).ConfigureAwait(false);
            await output.WriteLineAsync($"push relay {options.BaseAddress.Host}: {status.Health}{(status.Since is { } since ? $" since {InstallationKeyStore.Stamp(since)}" : string.Empty)}").ConfigureAwait(false);
            await output.WriteLineAsync($"key {status.KeyId ?? "none"} ({status.KeyState ?? "-"}), fingerprint {status.Fingerprint ?? "-"}; licence version shown to the relay: {status.LicenceVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}").ConfigureAwait(false);
            if (status.CheckedAt is { } checkedAt)
            {
                await output.WriteLineAsync($"last checked {InstallationKeyStore.Stamp(checkedAt)}").ConfigureAwait(false);
            }

            await output.WriteLineAsync(Advice(status.Health)).ConfigureAwait(false);
            return status.Health == PushRelayClientHealth.Ok ? 0 : 3;
        }

        var code = option("tenant");
        var licenceFile = await new LicenceMaintenance(controlPlane, secrets, clock).LicenceFileAsync(code, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {code} has no entitlement in force to show the relay.");
        var newKey = string.Equals(optionalOption("new-key"), "yes", StringComparison.Ordinal);
        var result = await registrar.RegisterAsync(licenceFile, newKey, ct).ConfigureAwait(false);
        await output.WriteLineAsync($"push relay register {code}: {result.Health}{(result.Status is { } s ? $" (answer {s}{(result.Error is null ? string.Empty : ", " + result.Error)})" : string.Empty)}").ConfigureAwait(false);
        await output.WriteLineAsync($"key {result.KeyId}, fingerprint {result.Fingerprint}; licence version {result.LicenceVersion}").ConfigureAwait(false);
        await output.WriteLineAsync(Advice(result.Health)).ConfigureAwait(false);
        return result.Health == PushRelayClientHealth.Ok ? 0 : 3;
    }

    /// <summary>One plain sentence of what to do for each state word (the runbook has the long version).</summary>
    private static string Advice(string health) => health switch
    {
        PushRelayClientHealth.Ok => "The relay accepts this installation.",
        PushRelayClientHealth.NotRegistered => "No key is registered yet: run 'push relay register --tenant <code>', then ask the vendor to open the registration window for this licence, quoting the fingerprint.",
        PushRelayClientHealth.RegistrationClosed => "The relay will take this key only through a registration window: ask the vendor to open one for this licence, quoting the fingerprint, then run the command again.",
        PushRelayClientHealth.KeyRevoked => "The relay revoked this installation's key. Nothing registers by itself: tell the vendor, and after they open a registration window run 'push relay register --tenant <code> --new-key yes'. (If a '--new-key yes' run ended without an answer, run it again first: the relay may already hold the new key and need no window; ask the vendor only for 'registration_closed'.)",
        PushRelayClientHealth.LicenceRefused => "The relay refuses the licence (the mobile apps add-on, its end date or a block): see the vendor.",
        PushRelayClientHealth.LicenceStale => "The relay wants a newer licence check: run 'licence refresh' or wait for the hourly one.",
        PushRelayClientHealth.SignatureRefused => "The relay refuses the signature: check this server's clock, and that the key is the one registered.",
        PushRelayClientHealth.Unreachable => "The relay cannot be reached from this server: check the network and the address. Messages wait and are tried again.",
        PushRelayClientHealth.RateLimited => "The licence reached its sending limit at the relay for now; messages are tried again.",
        _ => "The relay or its push provider is not ready; messages are tried again.",
    };

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
