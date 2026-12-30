using System.Security.Cryptography;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Security;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>The kernel's password hasher behind the contract <see cref="ISlowHashes"/> for modules (G21, R-3404): same settings, same limit on how many run at once.</summary>
public sealed class SlowHashes(IPasswordHasher hasher) : ISlowHashes
{
    /// <summary>The hash of a value nobody knows: compared when there is none, so both cases take the same work.</summary>
    private readonly Lazy<string> _decoy = new(() => hasher.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))), LazyThreadSafetyMode.PublicationOnly);

    public string Algorithm => hasher.Algorithm;

    public string Hash(string secret) => Limited(() => hasher.Hash(secret));

    public bool Matches(string secret, string? storedHash, string? algorithm) => Limited(() =>
    {
        var known = storedHash is not null && algorithm is not null;
        return hasher.Verify(secret, known ? storedHash! : _decoy.Value, known ? algorithm! : hasher.Algorithm, out _) && known;
    });

    private static T Limited<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch (PasswordHasherBusyException busy)
        {
            throw new SlowHashesBusyException(busy.Message, busy);
        }
    }
}
