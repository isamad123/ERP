using System.Data.Common;
using System.Text.Json;

namespace Erp.Kernel.Contracts.Notifications;

/// <summary>
/// One e-mail to an address that is not a user of the system (slice S1.66a, CR-136, R-696): the event code names a <c>direct</c> entry of a module's
/// notification catalogue (its texts in English and Urdu), <see cref="Values"/> are its general-class template values and <see cref="Secret"/> a one-time
/// code or link stored encrypted and filled into the text only when the e-mail is sent (as the identity e-mails of S1.11b2). <see cref="Calendar"/> is an
/// optional iCalendar text sent as the attachment <c>interview.ics</c> (slice S1.66b, R-934); it must hold nothing secret, because it is stored with the message.
/// </summary>
public sealed record DirectEmail(
    string Recipient,
    string EventCode,
    Guid? CompanyId,
    string Language,
    IReadOnlyDictionary<string, JsonElement> Values,
    IReadOnlyDictionary<string, string>? Secret = null,
    string? Calendar = null);

/// <summary>
/// Queues a direct e-mail in the caller's open transaction (additive kernel contract, S1.66a): the e-mail is sent only if the transaction commits. Refuses
/// an event code that is not a direct entry of the catalogue (<see cref="InvalidOperationException"/>). In-process only.
/// </summary>
public interface IDirectEmails
{
    Task QueueAsync(DirectEmail email, DbTransaction transaction, CancellationToken cancellationToken);
}
