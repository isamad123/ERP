namespace Erp.Kernel.Contracts.Notifications;

/// <summary>
/// Whether a message may leave for a recipient (slice S1.63b, Build item 8, FR-KRN-TEN-05 finding 5). In production every recipient may be reached. In a UAT
/// or sandbox copy only the recipients on the copy's allow-list may (the operator's test addresses); every other e-mail, SMS, push, device read or webhook is
/// blocked before anything is sent, so a copy never writes to a real person or a real device. Every sender asks before it sends.
/// </summary>
public interface IOutboundGuard
{
    /// <summary>True when the bound database is a UAT or sandbox copy.</summary>
    bool IsCopy { get; }

    /// <summary>May a message of <paramref name="channel"/> reach <paramref name="recipient"/> (an e-mail address, a phone number, a device address)?</summary>
    bool MayReach(string channel, string recipient);
}

/// <summary>The channels an outbound message can take.</summary>
public static class OutboundChannels
{
    public const string Email = "email";
    public const string Sms = "sms";
    public const string Push = "push";
    public const string Device = "device";
    public const string Webhook = "webhook";
    public const string File = "file";
}
