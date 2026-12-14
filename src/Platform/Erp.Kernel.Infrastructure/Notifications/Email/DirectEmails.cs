using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Notifications.Email;

/// <summary>
/// The kernel's <see cref="IDirectEmails"/> (slice S1.66a, R-696): a module's direct catalogue entry rendered in the asked language (English when the
/// catalogue has no text in it) and put in <c>ntf.outbound_messages</c> with no user, by the system, in the caller's transaction; the sender job is asked
/// to run soon. The same path as the identity e-mails, so the secret is encrypted with the customer's key and wiped once the message ends.
/// </summary>
internal sealed class DirectEmails(NotificationCatalog catalog, IFieldEncryptorProvider encryptors, IClock clock) : IDirectEmails
{
    public async Task QueueAsync(DirectEmail email, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        var tx = transaction as NpgsqlTransaction ?? throw new InvalidOperationException("A direct e-mail is queued in the customer database's own transaction.");
        var spec = catalog.Find(email.EventCode);
        if (spec is null || !spec.Direct)
        {
            throw new InvalidOperationException($"{email.EventCode} is not a direct e-mail of the notification catalogue.");
        }

        if (string.IsNullOrWhiteSpace(email.Recipient) || email.Recipient.Length > 320 || email.Recipient.Contains('\n', StringComparison.Ordinal) || email.Recipient.Contains('\r', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A direct e-mail needs one recipient address.");
        }

        var now = clock.UtcNow;
        var encryptor = email.Secret is { Count: > 0 } ? await encryptors.GetAsync(cancellationToken).ConfigureAwait(false) : null;
        var language = email.Language is "ur" ? "ur" : "en";
        await EmailOutbox.QueueAsync(tx.Connection!, tx, spec, new QueuedEmail(null, email.Recipient, spec.Code, email.CompanyId, language, email.Values, null, null, now, null, email.Secret, email.Calendar),
            encryptor, BaselineSeed.SystemUserId, now, cancellationToken).ConfigureAwait(false);
        await EmailOutbox.RequestSendSoonAsync(tx.Connection!, tx, now, cancellationToken).ConfigureAwait(false);
    }
}
