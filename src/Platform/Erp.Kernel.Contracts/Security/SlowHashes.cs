namespace Erp.Kernel.Contracts.Security;

/// <summary>
/// The slow one-way hash of the product's own passwords (Argon2id), for a module that must recognise a short secret of a person without being able to read it (G21, R-3404; additive). What a module hands in should
/// already be keyed with the customer's key, so that a stolen database alone cannot be tried out.
/// </summary>
public interface ISlowHashes
{
    /// <summary>The label kept beside a new hash, so that its settings can be raised later.</summary>
    string Algorithm { get; }

    /// <exception cref="SlowHashesBusyException">The server is already working on as many as it allows.</exception>
    string Hash(string secret);

    /// <summary>
    /// Whether the secret belongs to the stored hash. Without a stored hash the answer is false after the same work, so the time taken does not tell that there is none.
    /// </summary>
    /// <exception cref="SlowHashesBusyException">The server is already working on as many as it allows.</exception>
    bool Matches(string secret, string? storedHash, string? algorithm);
}

/// <summary>Too many hashes are being worked out at once; nothing was compared. The caller asks the person to try again shortly.</summary>
public sealed class SlowHashesBusyException : Exception
{
    public SlowHashesBusyException()
        : base("Too many secret checks are running; try again shortly.")
    {
    }

    public SlowHashesBusyException(string message)
        : base(message)
    {
    }

    public SlowHashesBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
