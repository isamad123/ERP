using System.Collections.Concurrent;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.Notifications.Push.Relay;
using Microsoft.AspNetCore.TestHost;
using Npgsql;

namespace Erp.IntegrationTests.PushRelay;

/// <summary>
/// The customer side of the vendor push relay (slice S1.77b items 7 to 10; FR-KRN-NTF-09, FR-HRM-NTF-06; R-1090 to R-1099): the real adapter, registrar and signing
/// code against the real relay of S1.77a on its own login (<see cref="RelayRig"/>), reached through a handler that can be told to fail. Shows: registration only
/// through the vendor's window, exactly the five fields sent once per id, a message the relay would refuse sent with fallbacks, the relay down (breaker opens,
/// messages wait, state "unreachable", back when the relay is), a revoked key stopping sending with no automatic registration, a rotation, the licence presented
/// again, the relay's limits and provider trouble mapped to "try again".
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class RelayClientTests(TenancyFixture fx) : IAsyncLifetime
{
    private RelayRig rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => rig = await RelayRig.StartAsync(fx, Ct);

    public async ValueTask DisposeAsync() => await rig.DisposeAsync();

    /// <summary>One on-premises installation of a test: its settings, secret store, registrar and adapter, and a switch to take the relay away.</summary>
    private sealed class Site : IDisposable
    {
        public Site(RelayRig rig, string? keyRef = null)
        {
            Rig = rig;
            Options = PushRelayClientOptions.From("https://" + TenancyFixture.ConsoleHost + "/", keyRef ?? "push/relay/" + Guid.NewGuid().ToString("N")[..8])!;
            Secrets = new MemorySecrets();
            Keys = new InstallationKeyStore(Options, Secrets);
            Handler = new Wire(rig.H.App.GetTestServer().CreateHandler());
            Registrar = new PushRelayRegistrar(Options, Keys, rig.Clock, Handler);
            Breakers = new ConnectorBreakers(rig.Clock);
            Provider = new RelayPushProvider(Options, Keys, rig.Clock, Breakers, Handler);
        }

        public RelayRig Rig { get; }

        public PushRelayClientOptions Options { get; }

        public MemorySecrets Secrets { get; }

        public InstallationKeyStore Keys { get; }

        public Wire Handler { get; }

        public PushRelayRegistrar Registrar { get; }

        public ConnectorBreakers Breakers { get; }

        public RelayPushProvider Provider { get; }

        public void Dispose()
        {
            Provider.Dispose();
            Registrar.Dispose();
        }
    }

    /// <summary>The line to the relay: counts calls, and can be cut.</summary>
    private sealed class Wire(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Calls;
        public bool Down;

        /// <summary>The request reaches the relay and is committed, but the answer is lost on the way back.</summary>
        public bool DropReply;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Down)
            {
                throw new HttpRequestException("connection refused (device-token-0001)");
            }

            var response = await base.SendAsync(request, cancellationToken);
            return DropReply ? throw new HttpRequestException("connection reset after the relay answered") : response;
        }
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new();

        public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => Task.FromResult(_values.TryGetValue(reference, out var v) ? v : null);

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken)
        {
            _values[reference] = value;
            return Task.CompletedTask;
        }

        public string? Raw(string reference) => _values.GetValueOrDefault(reference);
    }

    private static PushMessage Message(Guid? id = null, string token = "device-token-0001", string title = "notifications.push.hrm.leave_request.approved", string? link = "/leave/requests/1",
        string language = "ur") => new(token, title, link, language, id ?? Guid.CreateVersion7());

    /// <summary>A registered installation: the vendor opened a window for the licence and the key registered through it.</summary>
    private async Task<(Site Site, string Code, string Licence)> RegisteredAsync()
    {
        var site = new Site(rig);
        var code = RelayRig.NewCode();
        var licence = rig.Licence(code);
        await rig.OpenWindowAsync(code, Ct);
        var registered = await site.Registrar.RegisterAsync(licence, newKey: false, Ct);
        Assert.Equal(PushRelayClientHealth.Ok, registered.Health);
        return (site, code, licence);
    }

    private async Task<DateTimeOffset> CheckedAsync(string code)
    {
        await using var cp = await rig.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("select licence_checked_at from cp.push_relay_licences where licence_code = $1", cp) { Parameters = { new NpgsqlParameter { Value = code } } };
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private async Task<long> InstallationRowsAsync(string code)
    {
        await using var cp = await rig.OpenAsync(Ct);
        return await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_installations i join cp.push_relay_licences l on l.id = i.push_relay_licence_id where l.licence_code = $1", Ct, code);
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_the_key_registers_only_through_the_vendors_window_and_the_relay_then_sends_exactly_the_five_fields_once_per_id()
    {
        using var site = new Site(rig);
        var code = RelayRig.NewCode();
        var licence = rig.Licence(code);

        // 1. No window: the key is made and kept, the relay says registration is closed, nothing is sent (the message waits).
        var closed = await site.Registrar.RegisterAsync(licence, newKey: false, Ct);
        Assert.Equal(PushRelayClientHealth.RegistrationClosed, closed.Health);
        Assert.Equal(PushRelayErrors.RegistrationClosed, closed.Error);
        Assert.Equal(PushDelivery.Retry, await site.Provider.SendAsync(Message(), Ct));
        Assert.Empty(rig.Provider.Sent);
        var pending = await site.Keys.GetAsync(Ct);
        Assert.Equal(InstallationKey.Pending, pending!.State);

        // 2. The vendor opens a window; the same key (same fingerprint the operator read out) registers.
        await rig.OpenWindowAsync(code, Ct);
        var registered = await site.Registrar.RegisterAsync(licence, newKey: false, Ct);
        Assert.Equal(PushRelayClientHealth.Ok, registered.Health);
        Assert.Equal(closed.KeyId, registered.KeyId);
        Assert.Equal(closed.Fingerprint, registered.Fingerprint);
        Assert.Equal(InstallationKey.Active, (await site.Keys.GetAsync(Ct))!.State);

        // 3. A message goes through the real relay (the adapter reads the key again within five minutes); the provider behind it is handed exactly the R-717 fields.
        var id = Guid.CreateVersion7();
        rig.Clock.Advance(RelayPushProvider.KeyCheck + TimeSpan.FromSeconds(1));
        Assert.Equal(PushDelivery.Delivered, await site.Provider.SendAsync(Message(id, token: "secret-device-token-AAA"), Ct));
        var handed = Assert.Single(rig.Provider.Sent);
        Assert.Equal(new PushMessage("secret-device-token-AAA", "notifications.push.hrm.leave_request.approved", "/leave/requests/1", "ur"), handed with { NotificationId = null });

        // 4. The same notification id is never sent twice (a retry after a lost answer).
        Assert.Equal(PushDelivery.Delivered, await site.Provider.SendAsync(Message(id, token: "secret-device-token-AAA"), Ct));
        Assert.Single(rig.Provider.Sent);
        Assert.Equal(PushRelayClientHealth.Ok, (await site.Registrar.StatusAsync(Ct)).Health);
    }

    [Fact]
    public async Task FR_HRM_NTF_06_S177b_a_title_link_or_language_the_relay_would_refuse_is_sent_as_a_fallback_and_nothing_else_leaves()
    {
        var (site, _, _) = await RegisteredAsync();
        using (site)
        {
            var sent = await site.Provider.SendAsync(Message(title: "Ayesha Khan salary 125000", link: "/payslips?name=Ayesha%20Khan&net=125000", language: "not a language"), Ct);
            Assert.Equal(PushDelivery.Delivered, sent);
            var handed = Assert.Single(rig.Provider.Sent);
            Assert.Equal(new PushMessage("device-token-0001", PushRelayClientRules.GenericTitleKey, null, "en"), handed with { NotificationId = null });

            // A token the relay would refuse never leaves the installation: it ends as an invalid token, no call is made.
            var calls = site.Handler.Calls;
            Assert.Equal(PushDelivery.InvalidToken, await site.Provider.SendAsync(Message(token: "has a space"), Ct));
            Assert.Equal(calls, site.Handler.Calls);
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_with_the_relay_down_the_breaker_opens_messages_wait_the_state_says_unreachable_and_sending_resumes_when_it_is_back()
    {
        var (site, _, _) = await RegisteredAsync();
        using (site)
        {
            site.Handler.Down = true;
            var before = site.Handler.Calls;
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(PushDelivery.Retry, await site.Provider.SendAsync(Message(), Ct)); // never an exception, and the token is in no failure text
            }

            Assert.Equal(before + 3, site.Handler.Calls);
            Assert.Equal(BreakerState.Open, site.Breakers.View(site.Options.BreakerKey).State);

            // Paused: no call goes out, the message stays queued (the S1.61b rules), and the health item says so.
            Assert.Equal(PushDelivery.Busy, await site.Provider.SendAsync(Message(), Ct)); // S1.76c H1: and it loses no try
            Assert.Equal(before + 3, site.Handler.Calls);
            var status = await site.Registrar.StatusAsync(Ct);
            Assert.Equal(PushRelayClientHealth.Unreachable, status.Health);
            Assert.False(status.NeedsPerson); // heals by itself
            Assert.DoesNotContain("device-token-0001", site.Secrets.Raw(site.Options.StatusRef));

            // The relay is back; after the pause one trial goes through and the breaker closes.
            site.Handler.Down = false;
            rig.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(PushDelivery.Delivered, await site.Provider.SendAsync(Message(), Ct));
            Assert.Equal(BreakerState.Closed, site.Breakers.View(site.Options.BreakerKey).State);
            Assert.Equal(PushRelayClientHealth.Ok, (await site.Registrar.StatusAsync(Ct)).Health);
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_a_revoked_key_stops_sending_and_nothing_registers_by_itself_until_a_person_registers_a_new_key_through_a_window()
    {
        var (site, code, licence) = await RegisteredAsync();
        using (site)
        {
            var key = (await site.Keys.GetAsync(Ct))!;
            await using (var cp = await rig.OpenAsync(Ct))
            {
                await TenancyFixture.ExecAsync(cp, "update cp.push_relay_installations set revoked_at = $2, revoked_by = $3, revoke_reason = 'test' where key_id = $1", Ct, key.KeyId, rig.Clock.UtcNow, rig.Fx.Admin.Id);
            }

            Assert.Equal(PushDelivery.Retry, await site.Provider.SendAsync(Message(), Ct));
            var status = await site.Registrar.StatusAsync(Ct);
            Assert.Equal(PushRelayClientHealth.KeyRevoked, status.Health);
            Assert.True(status.NeedsPerson);

            // Latched: the relay is not asked again with the revoked key.
            var calls = site.Handler.Calls;
            Assert.Equal(PushDelivery.Retry, await site.Provider.SendAsync(Message(), Ct));
            Assert.Equal(calls, site.Handler.Calls);

            // The licence refresh presents the licence with the key it has: refused, and it registers nothing (review S1.77 H1).
            var presented = await site.Registrar.PresentLicenceAsync(licence, Ct);
            Assert.Equal(PushRelayClientHealth.KeyRevoked, presented.Health);
            Assert.Equal(1, await InstallationRowsAsync(code));
            Assert.Equal(key.KeyId, (await site.Keys.GetAsync(Ct))!.KeyId);

            // A person asks for a new key: with no window the relay refuses it, and the next key is kept for when the window opens.
            var refused = await site.Registrar.RegisterAsync(licence, newKey: true, Ct);
            Assert.Equal(PushRelayClientHealth.RegistrationClosed, refused.Health);
            Assert.NotEqual(key.KeyId, refused.KeyId);
            Assert.Equal(1, await InstallationRowsAsync(code));
            await rig.OpenWindowAsync(code, Ct);
            var registered = await site.Registrar.RegisterAsync(licence, newKey: true, Ct);
            Assert.Equal(PushRelayClientHealth.Ok, registered.Health);
            Assert.Equal(refused.KeyId, registered.KeyId); // the same next key, so the fingerprint read out stays valid
            Assert.Equal(2, await InstallationRowsAsync(code));

            rig.Clock.Advance(RelayPushProvider.KeyCheck + TimeSpan.FromSeconds(1));
            Assert.Equal(PushDelivery.Delivered, await site.Provider.SendAsync(Message(), Ct));
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_a_new_key_replaces_a_working_one_by_rotation_endorsed_by_the_current_key_and_the_old_key_retires()
    {
        var (site, code, licence) = await RegisteredAsync();
        using (site)
        {
            var old = (await site.Keys.GetAsync(Ct))!;
            var rotated = await site.Registrar.RegisterAsync(licence, newKey: true, Ct);
            Assert.Equal(PushRelayClientHealth.Ok, rotated.Health); // no window needed: the current key hands the licence over
            Assert.NotEqual(old.KeyId, rotated.KeyId);
            Assert.Equal(rotated.KeyId, (await site.Keys.GetAsync(Ct))!.KeyId);
            Assert.Equal(2, await InstallationRowsAsync(code));

            rig.Clock.Advance(RelayPushProvider.KeyCheck + TimeSpan.FromSeconds(1));
            Assert.Equal(PushDelivery.Delivered, await site.Provider.SendAsync(Message(), Ct));
            Assert.Null(await site.Keys.GetNextAsync(Ct));
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_review_M1_a_rotation_the_relay_accepted_but_answered_403_for_the_licence_makes_the_new_key_the_key()
    {
        var (site, code, _) = await RegisteredAsync();
        using (site)
        {
            var old = (await site.Keys.GetAsync(Ct))!;
            // The vendor issued version 2 without the add-on: the relay registers the new key and answers 403 with the registration in the body.
            var rotated = await site.Registrar.RegisterAsync(rig.Licence(code, version: 2, mobileApps: false), newKey: true, Ct);
            Assert.True(rotated.Accepted);
            Assert.Equal(PushRelayClientHealth.LicenceRefused, rotated.Health);
            var key = (await site.Keys.GetAsync(Ct))!;
            Assert.Equal(rotated.KeyId, key.KeyId);
            Assert.NotEqual(old.KeyId, key.KeyId);
            Assert.True(key.IsActive);
            Assert.Null(await site.Keys.GetNextAsync(Ct)); // nothing left pending, so no false key_revoked after the old key's hour
            Assert.Equal(2, await InstallationRowsAsync(code));
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_review_M1_a_lost_answer_after_the_relay_committed_is_finished_by_running_the_command_again_without_a_window()
    {
        var (site, code, licence) = await RegisteredAsync();
        using (site)
        {
            site.Handler.DropReply = true;
            var lost = await site.Registrar.RegisterAsync(licence, newKey: true, Ct);
            Assert.Equal(PushRelayClientHealth.Unreachable, lost.Health);
            Assert.False(lost.Accepted);
            Assert.Equal(2, await InstallationRowsAsync(code)); // the relay did commit it
            var pending = (await site.Keys.GetNextAsync(Ct))!;

            site.Handler.DropReply = false;
            var again = await site.Registrar.RegisterAsync(licence, newKey: true, Ct); // no window is open: none is needed
            Assert.Equal(PushRelayClientHealth.Ok, again.Health);
            Assert.Equal(pending.KeyId, again.KeyId);
            Assert.Equal(pending.KeyId, (await site.Keys.GetAsync(Ct))!.KeyId);
            Assert.Null(await site.Keys.GetNextAsync(Ct));
            Assert.Equal(2, await InstallationRowsAsync(code));
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_presenting_the_licence_again_moves_the_relays_check_and_a_licence_without_the_add_on_is_named()
    {
        var (site, code, _) = await RegisteredAsync();
        using (site)
        {
            var first = await CheckedAsync(code);
            rig.Clock.Advance(TimeSpan.FromDays(3));
            var again = await site.Registrar.PresentLicenceAsync(rig.Licence(code, version: 2), Ct);
            Assert.Equal(PushRelayClientHealth.Ok, again.Health);
            Assert.Equal(2, again.LicenceVersion);
            Assert.True(await CheckedAsync(code) > first);

            var withoutAddOn = await site.Registrar.PresentLicenceAsync(rig.Licence(code, version: 3, mobileApps: false), Ct);
            Assert.Equal(PushRelayClientHealth.LicenceRefused, withoutAddOn.Health);
            Assert.True((await site.Registrar.StatusAsync(Ct)).NeedsPerson);
            Assert.Equal(PushDelivery.Retry, await site.Provider.SendAsync(Message(), Ct)); // the relay stops sending for it; the message waits
            Assert.Equal(PushRelayClientHealth.LicenceRefused, (await site.Registrar.StatusAsync(Ct)).Health);
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_the_relays_limit_and_its_providers_trouble_are_tried_again_and_never_open_the_breaker_or_end_a_token()
    {
        var (site, _, _) = await RegisteredAsync();
        using (site)
        {
            for (var i = 0; i < RelayRig.PerMinute; i++)
            {
                Assert.Equal(PushDelivery.Delivered, await site.Provider.SendAsync(Message(), Ct));
            }

            Assert.Equal(PushDelivery.Busy, await site.Provider.SendAsync(Message(), Ct)); // 429: the licence's minute is spent; the message loses no try (S1.76c H1)
            Assert.Equal(PushRelayClientHealth.RateLimited, (await site.Registrar.StatusAsync(Ct)).Health);
            Assert.Equal(BreakerState.Closed, site.Breakers.View(site.Options.BreakerKey).State);

            rig.Clock.Advance(TimeSpan.FromMinutes(2));
            rig.Provider.Outcome = PushDelivery.Retry; // Firebase is down behind the relay
            Assert.Equal(PushDelivery.Retry, await site.Provider.SendAsync(Message(), Ct));
            Assert.Equal(PushRelayClientHealth.ProviderUnavailable, (await site.Registrar.StatusAsync(Ct)).Health);
            Assert.Equal(BreakerState.Closed, site.Breakers.View(site.Options.BreakerKey).State);

            rig.Provider.Outcome = PushDelivery.Unregistered; // the app was removed: the token ends, as with direct sending
            rig.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(PushDelivery.Unregistered, await site.Provider.SendAsync(Message(), Ct));
            Assert.Equal(PushRelayClientHealth.Ok, (await site.Registrar.StatusAsync(Ct)).Health);
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_S177b_a_wrong_clock_is_named_and_the_signature_refused_state_asks_for_a_person()
    {
        var (site, _, _) = await RegisteredAsync();
        using (site)
        {
            var skewed = new Site(rig, site.Options.KeyRef);
            var raw = site.Secrets.Raw(site.Options.KeyRef)!;
            await skewed.Secrets.PutAsync(skewed.Options.KeyRef, raw, Ct);
            using var wrongClock = new RelayPushProvider(skewed.Options, skewed.Keys, new Skew(rig.Clock, TimeSpan.FromHours(2)), skewed.Breakers, skewed.Handler);
            Assert.Equal(PushDelivery.Retry, await wrongClock.SendAsync(Message(), Ct));
            var status = await skewed.Registrar.StatusAsync(Ct);
            Assert.Equal(PushRelayClientHealth.SignatureRefused, status.Health);
            Assert.True(status.NeedsPerson);
            skewed.Dispose();
        }
    }

    [Fact]
    public async Task FR_KRN_ENT_04_S177b_the_licence_refresh_presents_the_licence_in_force_to_the_relay_every_time_and_a_failure_never_fails_the_refresh()
    {
        var code = "pr" + Guid.NewGuid().ToString("N")[..6];
        fx.Track(code);
        await fx.Provisioner().ProvisionAsync(fx.Admin, fx.Request(code, null), null, Ct);
        var presenter = new Presenter();
        var maintenance = new LicenceMaintenance(fx.WorkerOptions, fx.Secrets, rig.Clock, null, presenter);

        var first = Assert.Single(await maintenance.RunAsync(code, Ct));
        Assert.Null(first.Error);
        Assert.Equal(PushRelayClientHealth.Ok, first.PushRelay);
        Assert.Single(presenter.Files);
        var file = SignedEntitlement.Parse(presenter.Files[0]);
        Assert.Equal(code, file.Payload.Tenant);
        Assert.Equal(await maintenance.LicenceFileAsync(code, Ct), presenter.Files[0]); // the command registers the same file

        await maintenance.RunAsync(code, Ct);
        Assert.Equal(2, presenter.Files.Count); // at every refresh, not only when the version changes

        presenter.Fail = true;
        var failed = Assert.Single(await maintenance.RunAsync(code, Ct));
        Assert.Null(failed.Error);
        Assert.Equal("error", failed.PushRelay);

        var without = Assert.Single(await new LicenceMaintenance(fx.WorkerOptions, fx.Secrets, rig.Clock).RunAsync(code, Ct));
        Assert.Null(without.PushRelay); // an installation that does not use the relay is untouched
    }

    private sealed class Presenter : IPushRelayClient
    {
        public List<string> Files { get; } = [];

        public bool Fail { get; set; }

        public Task<PushRelayRegistration> PresentLicenceAsync(string licenceFile, CancellationToken cancellationToken)
        {
            Files.Add(licenceFile);
            return Fail
                ? throw new InvalidOperationException("relay failure with secret text")
                : Task.FromResult(new PushRelayRegistration(PushRelayClientHealth.Ok, 200, null, "k", "f", 1, true));
        }
    }

    private sealed class Skew(Erp.BuildingBlocks.Domain.Time.IClock inner, TimeSpan by) : Erp.BuildingBlocks.Domain.Time.IClock
    {
        public DateTimeOffset UtcNow => inner.UtcNow + by;
    }
}
