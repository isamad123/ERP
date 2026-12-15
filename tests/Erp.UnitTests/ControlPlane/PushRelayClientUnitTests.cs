using System.Security.Cryptography;
using System.Text.Json;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.Notifications.Push.Relay;

namespace Erp.UnitTests.ControlPlane;

/// <summary>
/// Slice S1.77b (FR-KRN-NTF-09, FR-HRM-NTF-06; R-1090 to R-1096): the customer side of the push relay, pure parts: exactly the five fields leave, a field the relay
/// would refuse is replaced, every answer of the relay has one meaning, the signature is the one the relay verifies, settings are all required, the key's
/// fingerprint is what the console shows.
/// </summary>
public sealed class PushRelayClientUnitTests
{
    private static readonly Guid Id = Guid.Parse("0197a1c2-0000-7000-8000-000000000001");

    [Fact]
    public void FR_HRM_NTF_06_S177b_a_send_carries_exactly_the_five_fields_and_the_relays_own_parser_accepts_it()
    {
        var prepared = PushRelayClientRules.Prepare(new PushMessage("fcm-token:abc_123", "notifications.push.hrm.leave_request.approved", "/leave/requests/0197a1c2", "ur"), Id);
        var body = PushRelayClientRules.SendBody(prepared.Message!);

        using var json = JsonDocument.Parse(body);
        Assert.Equal(PushRelayContent.SendFields.Order(StringComparer.Ordinal), json.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var parsed = PushRelayContent.ParseSend(body);
        Assert.Null(parsed.Error);
        Assert.Equal(new PushRelayMessage(Id, "fcm-token:abc_123", "notifications.push.hrm.leave_request.approved", "/leave/requests/0197a1c2", "ur"), parsed.Value);
    }

    [Fact]
    public void FR_HRM_NTF_06_S177b_a_message_without_a_link_sends_a_null_link()
    {
        var body = PushRelayClientRules.SendBody(PushRelayClientRules.Prepare(new PushMessage("tok", "notifications.push.generic", null, "en"), Id).Message!);
        Assert.Null(PushRelayContent.ParseSend(body).Error);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("link").ValueKind);
    }

    [Theory]
    [InlineData("Ayesha Khan salary", "/payslips?name=Ayesha%20Khan&net=125000", "xx-yy-zz")]
    [InlineData("notifications.push.Hrm", "https://example.org/x", "")]
    [InlineData("", "/a b", "english")]
    public void FR_HRM_NTF_06_S177b_a_title_link_or_language_the_relay_would_refuse_becomes_the_fallback_and_never_reaches_the_relay(string title, string link, string language)
    {
        var prepared = PushRelayClientRules.Prepare(new PushMessage("tok", title, link, language), Id).Message!;

        Assert.Equal(PushRelayClientRules.GenericTitleKey, prepared.TitleKey);
        Assert.Null(prepared.Link);
        Assert.Equal(PushRelayClientRules.FallbackLanguage, prepared.Language);
        Assert.Null(PushRelayContent.ParseSend(PushRelayClientRules.SendBody(prepared)).Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("tokén")]
    public void FR_KRN_NTF_09_S177b_a_token_the_relay_would_refuse_is_not_sent_at_all(string token) =>
        Assert.True(PushRelayClientRules.Prepare(new PushMessage(token, "notifications.push.generic", null, "en"), Id).IsTokenInvalid);

    [Theory]
    [InlineData(200, null, "delivered", PushDelivery.Delivered, "ok", true)]
    [InlineData(200, null, "invalid_token", PushDelivery.InvalidToken, "ok", true)]
    [InlineData(200, null, "unregistered", PushDelivery.Unregistered, "ok", true)]
    [InlineData(200, null, "retry", PushDelivery.Retry, "provider_unavailable", true)]
    [InlineData(200, null, "something_new", PushDelivery.Retry, "unreachable", false)]
    [InlineData(401, "errors.push_relay.key_revoked", null, PushDelivery.Retry, "key_revoked", true)]
    [InlineData(401, "errors.push_relay.signature_invalid", null, PushDelivery.Retry, "signature_refused", true)]
    [InlineData(401, "errors.push_relay.time_outside_window", null, PushDelivery.Retry, "signature_refused", true)]
    [InlineData(401, "errors.push_relay.key_unknown", null, PushDelivery.Retry, "signature_refused", true)]
    [InlineData(403, "errors.push_relay.licence_stale", null, PushDelivery.Retry, "licence_stale", true)]
    [InlineData(403, "errors.push_relay.not_licensed", null, PushDelivery.Retry, "licence_refused", true)]
    [InlineData(403, "errors.push_relay.licence_expired", null, PushDelivery.Retry, "licence_refused", true)]
    [InlineData(403, "errors.push_relay.licence_blocked", null, PushDelivery.Retry, "licence_refused", true)]
    [InlineData(429, "errors.push_relay.rate_limited", null, PushDelivery.Retry, "rate_limited", true)]
    [InlineData(503, "errors.push_relay.provider_unavailable", null, PushDelivery.Retry, "provider_unavailable", true)]
    [InlineData(503, "errors.push_relay.limits_not_set", null, PushDelivery.Retry, "provider_unavailable", true)]
    [InlineData(409, "errors.push_relay.in_progress", null, PushDelivery.Retry, "ok", true)]
    [InlineData(502, null, null, PushDelivery.Retry, "unreachable", false)]
    [InlineData(404, null, null, PushDelivery.Retry, "unreachable", false)]
    public void FR_KRN_NTF_09_S177b_every_answer_of_the_relay_has_one_meaning_and_only_a_delivered_word_is_delivered(int status, string? error, string? outcome, PushDelivery delivery, string health, bool reached)
    {
        var verdict = PushRelayClientRules.Read(status, error, outcome, null);
        Assert.Equal(delivery, verdict.Delivery);
        Assert.Equal(health, verdict.Health);
        Assert.Equal(reached, verdict.Reached);
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_a_refused_token_ends_but_any_other_refused_field_never_ends_a_token()
    {
        Assert.Equal(PushDelivery.InvalidToken, PushRelayClientRules.Read(400, PushRelayErrors.ContentRefused, null, ["token"]).Delivery);
        Assert.Equal(PushDelivery.Retry, PushRelayClientRules.Read(400, PushRelayErrors.ContentRefused, null, ["link"]).Delivery);
        Assert.Equal(PushDelivery.Retry, PushRelayClientRules.Read(400, PushRelayErrors.ContentRefused, null, null).Delivery);
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_the_registration_answers_name_what_is_wrong()
    {
        Assert.Equal("ok", PushRelayClientRules.ReadRegistration(201, null));
        Assert.Equal("ok", PushRelayClientRules.ReadRegistration(200, null));
        Assert.Equal("registration_closed", PushRelayClientRules.ReadRegistration(403, PushRelayErrors.RegistrationClosed));
        Assert.Equal("registration_closed", PushRelayClientRules.ReadRegistration(409, PushRelayErrors.EndorsementRequired));
        Assert.Equal("key_revoked", PushRelayClientRules.ReadRegistration(401, PushRelayErrors.KeyRevoked));
        Assert.Equal("licence_refused", PushRelayClientRules.ReadRegistration(403, PushRelayErrors.NotLicensed));
        Assert.Equal("licence_stale", PushRelayClientRules.ReadRegistration(409, PushRelayErrors.LicenceOlder));
        Assert.Equal("signature_refused", PushRelayClientRules.ReadRegistration(401, PushRelayErrors.SignatureInvalid));
        Assert.Equal("unreachable", PushRelayClientRules.ReadRegistration(500, null));
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_only_the_title_and_the_field_names_are_read_from_a_problem_answer_never_text_that_could_quote_a_value()
    {
        var (error, problems) = PushRelayClientRules.ReadProblem("""{"title":"errors.push_relay.content_refused","detail":"token device-token-0001 is bad","problems":["token","link","bad name!"]}""");
        Assert.Equal(PushRelayErrors.ContentRefused, error);
        Assert.Equal(["token", "link"], problems);
        Assert.Null(PushRelayClientRules.ReadProblem("""{"title":"<html>device-token-0001</html>"}""").Error);
        Assert.Null(PushRelayClientRules.ReadProblem("not json device-token-0001").Error);
        Assert.Equal("delivered", PushRelayClientRules.ReadOutcome("""{"outcome":"delivered","duplicate":false}"""));
        Assert.Null(PushRelayClientRules.ReadOutcome("[]"));
        Assert.Equal(30, PushRelayClientRules.RetryAfter("30"));
        Assert.Null(PushRelayClientRules.RetryAfter("-1"));
        Assert.Null(PushRelayClientRules.RetryAfter("86400"));
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_the_registration_body_is_what_the_relays_parser_reads_and_a_rotation_carries_its_endorsement()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var first = PushRelayContent.ParseRegistration(PushRelayClientRules.RegistrationBody("{\"licence\":true}", "inst-0123456789abcdef", publicKey, null, null));
        Assert.Null(first.Error);
        Assert.Null(first.Value!.ReplacesKeyId);
        Assert.Equal(publicKey, first.Value.PublicKey);

        var rotation = PushRelayContent.ParseRegistration(PushRelayClientRules.RegistrationBody("{}", "inst-0123456789abcdef", publicKey, "inst-aaaaaaaaaaaaaaaa", [1, 2, 3]));
        Assert.Null(rotation.Error);
        Assert.Equal("inst-aaaaaaaaaaaaaaaa", rotation.Value!.ReplacesKeyId);
        Assert.Equal([1, 2, 3], rotation.Value.Endorsement);
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_review_M1_a_403_that_carries_the_registration_of_this_key_counts_as_accepted_and_nothing_else_does()
    {
        const string withResult = """{"title":"errors.push_relay.not_licensed","result":{"licenceCode":"x","keyId":"inst-0123456789abcdef","licenceVersion":2}}""";
        Assert.True(PushRelayClientRules.RegistrationAccepted(201, null, "inst-0123456789abcdef"));
        Assert.True(PushRelayClientRules.RegistrationAccepted(403, withResult, "inst-0123456789abcdef"));
        Assert.False(PushRelayClientRules.RegistrationAccepted(403, withResult, "inst-ffffffffffffffff")); // another key
        Assert.False(PushRelayClientRules.RegistrationAccepted(403, """{"title":"errors.push_relay.registration_closed"}""", "inst-0123456789abcdef"));
        Assert.False(PushRelayClientRules.RegistrationAccepted(409, withResult, "inst-0123456789abcdef"));
        Assert.False(PushRelayClientRules.RegistrationAccepted(403, "not json", "inst-0123456789abcdef"));
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_review_L2_L3_a_key_never_prints_its_private_part_and_a_damaged_key_has_no_fingerprint_instead_of_an_error()
    {
        var key = InstallationKey.Generate();
        Assert.DoesNotContain(key.PrivateKey, key.ToString(), StringComparison.Ordinal);
        Assert.NotNull(key.TryFingerprint());
        Assert.Null((key with { PrivateKey = "not base64 !" }).TryFingerprint());
        Assert.Null((key with { PrivateKey = Convert.ToBase64String([1, 2, 3]) }).TryFingerprint());
    }

    [Fact]
    public void FR_KRN_NTF_09_S177b_the_signature_is_the_one_the_relay_verifies_and_a_nonce_is_always_valid_and_new()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var options = PushRelayClientOptions.From("https://relay.example.test/", "push/relay/key")!;
        var body = PushRelayClientRules.SendBody(PushRelayClientRules.Prepare(new PushMessage("tok", "notifications.push.generic", null, "en"), Id).Message!);
        var nonce = PushRelayHttp.NewNonce();
        using var request = PushRelayHttp.Build(options, PushRelayProtocol.SendPath, body, "inst-0123456789abcdef", key, 1797000000, nonce);

        Assert.Equal(new Uri("https://relay.example.test/api/push-relay/send"), request.RequestUri);
        Assert.True(PushRelayProtocol.IsNonce(nonce));
        Assert.NotEqual(nonce, PushRelayHttp.NewNonce());
        var signature = Convert.FromBase64String(request.Headers.GetValues(PushRelayProtocol.SignatureHeader).Single());
        Assert.True(PushRelayProtocol.Verify(key.ExportSubjectPublicKeyInfo(), PushRelayProtocol.StringToSign("POST", PushRelayProtocol.SendPath, "inst-0123456789abcdef", 1797000000, nonce, body), signature));
        Assert.Equal("1797000000", request.Headers.GetValues(PushRelayProtocol.TimeHeader).Single());
        Assert.Equal(4, request.Headers.Count(h => h.Key.StartsWith("X-Erp-Relay-", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("https://relay.example.test/", "push/relay/key", true)]
    [InlineData("https://relay.example.test", "push/relay/key", true)]
    [InlineData("http://relay.example.test/", "push/relay/key", false)]
    [InlineData("https://relay.example.test/prefix/", "push/relay/key", false)]
    [InlineData("https://relay.example.test/?x=1", "push/relay/key", false)]
    [InlineData("https://user:pw@relay.example.test/", "push/relay/key", false)]
    [InlineData("https://relay.example.test/", "", false)]
    [InlineData(null, "push/relay/key", false)]
    [InlineData("https://relay.example.test/", null, false)]
    public void NFR_21_S177b_both_relay_settings_are_required_the_address_is_https_host_only_and_nothing_has_a_default(string? address, string? keyRef, bool valid) =>
        Assert.Equal(valid, PushRelayClientOptions.From(address, keyRef) is not null);

    [Fact]
    public void FR_KRN_NTF_09_S177b_a_key_is_p256_and_its_fingerprint_is_the_first_16_hex_characters_of_the_sha256_the_console_shows()
    {
        var key = InstallationKey.Generate();
        Assert.Matches("^inst-[0-9a-f]{16}$", key.KeyId);
        Assert.True(PushRelayProtocol.IsKeyId(key.KeyId));
        Assert.Equal(InstallationKey.Pending, key.State);
        Assert.True(PushRelayProtocol.IsP256PublicKey(key.PublicKey()));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(key.PublicKey()))[..16], key.Fingerprint());
        using var opened = key.Open();
        Assert.Equal(key.PublicKey(), opened.ExportSubjectPublicKeyInfo());
        Assert.NotEqual(key.KeyId, InstallationKey.Generate().KeyId);
    }

    [Theory]
    [InlineData("ok", false)]
    [InlineData("unreachable", false)]
    [InlineData("rate_limited", false)]
    [InlineData("provider_unavailable", false)]
    [InlineData("licence_stale", false)]
    [InlineData("key_revoked", true)]
    [InlineData("licence_refused", true)]
    [InlineData("signature_refused", true)]
    [InlineData("registration_closed", true)]
    [InlineData("not_registered", true)]
    public void FR_KRN_NTF_09_S177b_the_states_that_heal_by_themselves_do_not_ask_for_a_person(string health, bool needsPerson) =>
        Assert.Equal(needsPerson, PushRelayClientHealth.NeedsPerson(health));
}
