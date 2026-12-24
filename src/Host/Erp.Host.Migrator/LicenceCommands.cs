using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;

namespace Erp.Host.Migrator;

/// <summary>
/// Licence revocation commands (S1.74a-r1, FR-KRN-ENT-10, R-1259). Vendor side: <c>licence revoke --licence-id --reason</c> [as],
/// <c>licence revocation-list --key-id --private-key --out</c> (off-line: the private key is read from the file named, never stored), <c>signing-key revoke --key-id</c>.
/// Installation side: <c>licence revocation-list apply --file</c> (host-only, like <c>licence refresh</c>); <c>licence clock-reset-request</c> and
/// <c>licence clock-reset</c> [as] (review M5, R-1256 as amended).
/// </summary>
internal static class LicenceCommands
{
    public static async Task<int> RunAsync(string command, TextWriter output, Func<string, string> option, Func<string, string?> optional, ControlPlaneOptions controlPlane, ISecretStore secrets, IClock clock,
        Func<string, string, CancellationToken, Task<PlatformActor>> authorize, Func<CancellationToken, Task<PlatformActor>> hostActor, CancellationToken ct)
    {
        var revocations = new LicenceRevocations(controlPlane, secrets, clock);
        switch (command)
        {
            case "licence revoke":
            {
                var actor = await authorize(PlatformPermissions.EntitlementsManage, command, ct).ConfigureAwait(false);
                var id = Guid.TryParse(option("licence-id"), out var parsed) ? parsed : throw new ArgumentException("--licence-id is not a licence id.");
                var added = await revocations.RevokeAsync(actor, id, option("reason"), ct).ConfigureAwait(false);
                await output.WriteLineAsync(added ? $"licence {id}: revoked; publish a new list with licence revocation-list" : $"licence {id}: was already revoked").ConfigureAwait(false);
                return 0;
            }

            case "licence revocation-list":
            {
                var revoked = await revocations.RevokedAsync(ct).ConfigureAwait(false);
                var list = LicenceRevocations.SignList(revoked, clock.UtcNow, option("key-id"), await File.ReadAllTextAsync(option("private-key"), ct).ConfigureAwait(false));
                await File.WriteAllTextAsync(option("out"), list, ct).ConfigureAwait(false);
                await output.WriteLineAsync($"revocation list: {revoked.Count} licence id(s), signed with {option("key-id")}").ConfigureAwait(false);
                return 0;
            }

            case "licence revocation-list apply":
            {
                var applied = await revocations.ApplyListAsync(await File.ReadAllTextAsync(option("file"), ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"revocation list of {applied.IssuedAt:yyyy-MM-dd HH:mm}Z: {applied.Listed} listed, {applied.Added} new").ConfigureAwait(false);
                foreach (var code in applied.CustomersNowReadOnly)
                {
                    await output.WriteLineAsync($"{code}: the licence in force is revoked; the customer is read-only until a new licence file is applied").ConfigureAwait(false);
                }

                return applied.CustomersNowReadOnly.Count > 0 ? 3 : 0;
            }

            case "licence record":
            {
                // Review S1.74a2 M2 (R-1387): the vendor's record of an on-premises customer's issued licence, for the licence service.
                var actor = await authorize(PlatformPermissions.EntitlementsManage, command, ct).ConfigureAwait(false);
                var result = await new LicenceRecords(controlPlane, clock).RecordAsync(actor, option("tenant"), optional("name"), optional("country"), optional("region"),
                    optional("size"), await File.ReadAllTextAsync(option("file"), ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                await output.WriteLineAsync(result.AlreadyRecorded
                    ? $"{result.Code}: version {result.Version} was already recorded; nothing changed"
                    : $"{result.Code}: version {result.Version} recorded ({result.Status}){(result.CustomerAdded ? ", on-premises customer record added" : string.Empty)}").ConfigureAwait(false);
                return 0;
            }

            case "licence clock-reset-request":
            {
                // Review S1.74a2 M5 (R-1256 as amended): the recorded recovery from a forward clock jump; a second platform admin approves it.
                var actor = await authorize(PlatformPermissions.EntitlementsManage, command, ct).ConfigureAwait(false);
                var id = await new ClockReset(controlPlane, secrets, clock).AskAsync(actor, option("tenant"), option("reason"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"{option("tenant")}: licence clock reset asked for (request {id}); another platform admin approves it, then run licence clock-reset within 24 hours").ConfigureAwait(false);
                return 0;
            }

            case "licence clock-reset":
            {
                var actor = await authorize(PlatformPermissions.EntitlementsManage, command, ct).ConfigureAwait(false);
                var reset = await new ClockReset(controlPlane, secrets, clock).ApplyAsync(actor, option("tenant"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"{option("tenant")}: licence clock marks set to {reset.ResetAt:O}; audit entries up to {reset.IgnoredUpTo:O} no longer count; run licence refresh --tenant {option("tenant")}").ConfigureAwait(false);
                return 0;
            }

            case "signing-key revoke":
            {
                var actor = await hostActor(ct).ConfigureAwait(false);
                var changed = await revocations.RevokeKeyAsync(actor, option("key-id"), ct).ConfigureAwait(false);
                await output.WriteLineAsync(changed ? $"signing key {option("key-id")}: revoked" : $"signing key {option("key-id")}: not found or already revoked").ConfigureAwait(false);
                return 0;
            }

            default:
                throw new ArgumentException($"Unknown command '{command}'.");
        }
    }

    /// <summary>The vendor licence keys built into this release (R-1255): reads no setting and no database, so the installer can ask before either exists.</summary>
    public static async Task<int> TrustAsync(TextWriter output)
    {
        var trust = EntitlementTrust.Embedded;
        await output.WriteLineAsync($"vendor licence keys built into this release: {trust.Count}").ConfigureAwait(false);
        return trust.Count > 0 ? 0 : 3;
    }
}
