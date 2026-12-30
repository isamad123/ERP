using System.Globalization;
using System.Net;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// E-mails the activation link of a vendor staff member to that person's own address through the operator relay (<c>Mail:Smtp:*</c>,
/// <c>Mail:From</c>; docs/runbooks/mail-setup.md), so that no admin ever sees the link (slice S1.17b, S1.17a review finding 4, ruled by the
/// product owner 2026-12-01). The platform has no customer to pick a connector from: only the operator relay is used. Without a relay,
/// or when it refuses, nothing is sent and the caller says "link not sent"; the link is never logged or returned.
/// </summary>
public sealed partial class PlatformMailer(MailOptions options, ISecretStore secrets, IEmailTransport transport, ILogger<PlatformMailer>? logger = null) : IPlatformMailer
{
    private readonly ILogger log = logger ?? NullLogger<PlatformMailer>.Instance;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Platform activation mail not sent: the operator relay is not set (Mail:Smtp:Host and Mail:From).")]
    private static partial void NoRelay(ILogger logger);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Platform activation mail refused by the operator relay (permanent: {Permanent}, connection failed: {ConnectionFailed}): {Reason}")]
    private static partial void Refused(ILogger logger, bool permanent, bool connectionFailed, string? reason);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Platform activation mail not sent: the operator relay could not be used ({ErrorType}).")]
    private static partial void Unreachable(ILogger logger, string errorType);

    public Task<bool> SendActivationAsync(string email, string displayName, string url, DateTimeOffset expiresAt, bool reset, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return SendAsync(from => Compose(from, email, displayName, url, expiresAt, reset), cancellationToken);
    }

    public Task<bool> SendCustomerAdminInvitationAsync(string email, string displayName, string customerName, string url, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return SendAsync(from => ComposeInvitation(from, email, displayName, customerName, url, expiresAt), cancellationToken);
    }

    public Task<bool> SendOnCallAsync(string email, string subject, string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(text);
        return SendAsync(from =>
        {
            var domain = from.Contains('@', StringComparison.Ordinal) ? from[(from.IndexOf('@', StringComparison.Ordinal) + 1)..] : "localhost";
            return new OutgoingEmail("Platform console", from, null, email, subject, text, $"<p>{WebUtility.HtmlEncode(text).Replace("\n", "<br>", StringComparison.Ordinal)}</p>", $"<oncall.{Guid.NewGuid():N}@{domain}>");
        }, cancellationToken);
    }

    public Task<bool> SendClosingNoticeAsync(string email, string contactName, string customerName, DateOnly notBefore, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        return SendAsync(from => Offboarding.LeavingMails.Closed(from, email, contactName, customerName, notBefore), cancellationToken);
    }

    public Task<bool> SendDeletionCertificateAsync(string email, string contactName, string customerName, string number, DateTimeOffset deletedAt, DateOnly? outsideCopiesUntil, string certificateFile, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        return SendAsync(from => Offboarding.LeavingMails.Deleted(from, email, contactName, customerName, number, deletedAt, outsideCopiesUntil, certificateFile), cancellationToken);
    }

    private async Task<bool> SendAsync(Func<string, OutgoingEmail> compose, CancellationToken cancellationToken)
    {
        if (options.SmtpHost is null || options.FromAddress is not { } from)
        {
            NoRelay(log); // E2E-F7: say why; never the address or the link
            return false; // the caller records "link not sent" in the platform audit
        }

        try
        {
            var password = options.SmtpPasswordRef is null ? null : await secrets.GetAsync(options.SmtpPasswordRef, cancellationToken).ConfigureAwait(false);
            var server = new MailServer(options.SmtpHost, options.SmtpPort, options.SmtpSecurity, options.SmtpUsername, password, from);
            await using var session = await transport.OpenAsync(server, cancellationToken).ConfigureAwait(false);
            var result = await session.SendAsync(compose(from), cancellationToken).ConfigureAwait(false);
            if (!result.Sent)
            {
                Refused(log, result.Permanent, result.ConnectionFailed, result.Error);
            }

            return result.Sent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Unreachable(log, ex.GetType().Name);
            return false; // the relay could not be reached; an admin sends the link again later
        }
    }

    internal static OutgoingEmail ComposeInvitation(string from, string to, string displayName, string customerName, string url, DateTimeOffset expiresAt)
    {
        var until = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var text = $"Hello {displayName},\n\nYou are the first administrator of {customerName}. Use this link to choose your password and sign in.\n\n{url}\n\nThe link works once and ends on {until}.\n";
        var html = $"<p>Hello {WebUtility.HtmlEncode(displayName)},</p><p>You are the first administrator of {WebUtility.HtmlEncode(customerName)}. Use this link to choose your password and sign in.</p>"
            + $"<p><a href=\"{WebUtility.HtmlEncode(url)}\">{WebUtility.HtmlEncode(url)}</a></p><p>The link works once and ends on {WebUtility.HtmlEncode(until)}.</p>";
        var domain = from.Contains('@', StringComparison.Ordinal) ? from[(from.IndexOf('@', StringComparison.Ordinal) + 1)..] : "localhost";
        return new OutgoingEmail("Platform console", from, null, to, "Your administrator account is ready", text, html, $"<invite.{Guid.NewGuid():N}@{domain}>");
    }

    /// <summary>The message. Platform staff texts are English only (R-358); the link is the only secret in it and it is used once.</summary>
    internal static OutgoingEmail Compose(string from, string to, string displayName, string url, DateTimeOffset expiresAt, bool reset)
    {
        var until = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var subject = reset ? "Platform console: set up your sign-in again" : "Platform console: activate your account";
        var intro = reset ? "Your platform console sign-in was reset. Use this link to choose a new password and set up your authenticator app."
            : "A platform console account was created for you. Use this link to choose a password and set up your authenticator app.";
        var text = $"Hello {displayName},\n\n{intro}\n\n{url}\n\nThe link works once and ends on {until}. If you did not expect this message, do not open the link and tell a platform admin.\n";
        var html = $"<p>Hello {WebUtility.HtmlEncode(displayName)},</p><p>{WebUtility.HtmlEncode(intro)}</p><p><a href=\"{WebUtility.HtmlEncode(url)}\">{WebUtility.HtmlEncode(url)}</a></p>"
            + $"<p>The link works once and ends on {WebUtility.HtmlEncode(until)}. If you did not expect this message, do not open the link and tell a platform admin.</p>";
        var domain = from.Contains('@', StringComparison.Ordinal) ? from[(from.IndexOf('@', StringComparison.Ordinal) + 1)..] : "localhost";
        return new OutgoingEmail("Platform console", from, null, to, subject, text, html, $"<platform.{Guid.NewGuid():N}@{domain}>");
    }
}
