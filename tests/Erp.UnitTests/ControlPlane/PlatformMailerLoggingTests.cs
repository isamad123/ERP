using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Microsoft.Extensions.Logging;

namespace Erp.UnitTests.ControlPlane;

/// <summary>E2E-F7: when the operator relay does not take a platform mail, the mailer says why in the log (and still answers false), and the log never holds the address or the link.</summary>
public sealed class PlatformMailerLoggingTests
{
    private const string Address = "someone@example.test";
    private const string Link = "https://console.example.test/activate?token=SECRETTOKEN";

    [Fact]
    public async Task E2E_F7_no_relay_set_answers_false_and_logs_why_without_the_address_or_link()
    {
        var log = new ListLogger();
        var mailer = new PlatformMailer(MailOptions.None, new NoSecrets(), new FakeTransport(new EmailSendResult(true, false, null, null)), log);

        Assert.False(await mailer.SendActivationAsync(Address, "Someone", Link, DateTimeOffset.UnixEpoch, false, CancellationToken.None));

        Assert.Contains(log.Lines, l => l.Contains("operator relay is not set", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains(Address, StringComparison.Ordinal) || l.Contains("SECRETTOKEN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task E2E_F7_a_relay_that_refuses_is_logged_with_its_reason()
    {
        var log = new ListLogger();
        var mailer = new PlatformMailer(Relay(), new NoSecrets(), new FakeTransport(new EmailSendResult(false, true, "the relay refused the sender", null)), log);

        Assert.False(await mailer.SendCustomerAdminInvitationAsync(Address, "Someone", "Customer", Link, DateTimeOffset.UnixEpoch, CancellationToken.None));

        Assert.Contains(log.Lines, l => l.Contains("refused by the operator relay", StringComparison.Ordinal) && l.Contains("the relay refused the sender", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains(Address, StringComparison.Ordinal) || l.Contains("SECRETTOKEN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task E2E_F7_a_relay_that_cannot_be_reached_is_logged_by_error_type()
    {
        var log = new ListLogger();
        var mailer = new PlatformMailer(Relay(), new NoSecrets(), new FakeTransport(null), log);

        Assert.False(await mailer.SendActivationAsync(Address, "Someone", Link, DateTimeOffset.UnixEpoch, true, CancellationToken.None));

        Assert.Contains(log.Lines, l => l.Contains("could not be used", StringComparison.Ordinal) && l.Contains("InvalidOperationException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task E2E_F7_a_mail_that_goes_out_logs_nothing()
    {
        var log = new ListLogger();
        var mailer = new PlatformMailer(Relay(), new NoSecrets(), new FakeTransport(new EmailSendResult(true, false, null, "ok")), log);

        Assert.True(await mailer.SendActivationAsync(Address, "Someone", Link, DateTimeOffset.UnixEpoch, false, CancellationToken.None));
        Assert.Empty(log.Lines);
    }

    private static MailOptions Relay() => MailOptions.None with { SmtpHost = "relay.example.test", FromAddress = "ops@example.test" };

    private sealed class NoSecrets : ISecretStore
    {
        public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeTransport(EmailSendResult? result) : IEmailTransport
    {
        public Task<IEmailSession> OpenAsync(MailServer server, CancellationToken cancellationToken) =>
            result is null ? throw new InvalidOperationException("no connection") : Task.FromResult<IEmailSession>(new Session(result));

        private sealed class Session(EmailSendResult result) : IEmailSession
        {
            public Task<EmailSendResult> SendAsync(OutgoingEmail email, CancellationToken cancellationToken) => Task.FromResult(result);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ListLogger : ILogger<PlatformMailer>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}
