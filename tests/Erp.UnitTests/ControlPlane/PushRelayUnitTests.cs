using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.ControlPlane.PushRelay;
using Erp.Kernel.Infrastructure.Notifications.Push;

namespace Erp.UnitTests.ControlPlane;

/// <summary>
/// Slice S1.77a (FR-KRN-NTF-09, FR-KRN-NTF-08, FR-HRM-NTF-06; R-770, R-777 to R-781): the relay's signing protocol, the content limit, the time window, key,
/// licence and limit decisions, and the server's FCM adapter (answers mapped, the service-account assertion, the access token reused and renewed when the key
/// in the secret store changes, nothing of the message in a failure).
/// </summary>
public sealed class PushRelayUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 30, 15, TimeSpan.Zero);

    private static byte[] Body(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    private static object Message(string? link = "/leave/requests/1", string title = "notifications.push.hrm.leave_request.approved") =>
        new { notificationId = Guid.CreateVersion7().ToString("D"), token = "fcm-token:abc_123", titleKey = title, link, language = "ur" };

    // ------------------------------------------------------------------ protocol

    [Fact]
    public void FR_KRN_NTF_09_a_signature_holds_only_for_the_exact_method_path_key_time_nonce_and_body()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var body = Body(Message());
        var text = PushRelayProtocol.StringToSign("post", PushRelayProtocol.SendPath, "inst-0001", 1797000000, "nonce-0123456789ab", body);
        var signature = PushRelayProtocol.Sign(key, text);

        Assert.True(PushRelayProtocol.Verify(publicKey, text, signature));
        Assert.StartsWith(PushRelayProtocol.Version + "\nPOST\n/api/push-relay/send\ninst-0001\n1797000000\nnonce-0123456789ab\n", text, StringComparison.Ordinal);
        foreach (var changed in new[]
        {
            PushRelayProtocol.StringToSign("POST", PushRelayProtocol.RegisterPath, "inst-0001", 1797000000, "nonce-0123456789ab", body),
            PushRelayProtocol.StringToSign("POST", PushRelayProtocol.SendPath, "inst-0002", 1797000000, "nonce-0123456789ab", body),
            PushRelayProtocol.StringToSign("POST", PushRelayProtocol.SendPath, "inst-0001", 1797000001, "nonce-0123456789ab", body),
            PushRelayProtocol.StringToSign("POST", PushRelayProtocol.SendPath, "inst-0001", 1797000000, "nonce-0123456789ac", body),
            PushRelayProtocol.StringToSign("POST", PushRelayProtocol.SendPath, "inst-0001", 1797000000, "nonce-0123456789ab", [.. body, (byte)' ']),
        })
        {
            Assert.False(PushRelayProtocol.Verify(publicKey, changed, signature)); // tampering with any part fails
        }

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(PushRelayProtocol.Verify(other.ExportSubjectPublicKeyInfo(), text, signature)); // another key
        Assert.False(PushRelayProtocol.Verify(publicKey, text, signature.AsSpan(0, 63))); // a short signature is false, never an exception
        Assert.False(PushRelayProtocol.Verify([1, 2, 3], text, signature)); // a malformed key too
    }

    [Fact]
    public void FR_KRN_NTF_09_only_P256_keys_are_accepted_and_ids_nonces_have_their_shapes()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);
        Assert.True(PushRelayProtocol.IsP256PublicKey(p256.ExportSubjectPublicKeyInfo()));
        Assert.False(PushRelayProtocol.IsP256PublicKey(p384.ExportSubjectPublicKeyInfo()));
        Assert.False(PushRelayProtocol.IsP256PublicKey(rsa.ExportSubjectPublicKeyInfo()));
        Assert.False(PushRelayProtocol.IsP256PublicKey([.. p256.ExportSubjectPublicKeyInfo(), 0])); // trailing bytes

        Assert.True(PushRelayProtocol.IsKeyId("acme-onprem-2026"));
        Assert.False(PushRelayProtocol.IsKeyId("short"));
        Assert.False(PushRelayProtocol.IsKeyId("Upper-Case-Key"));
        Assert.False(PushRelayProtocol.IsKeyId("-starts-with-hyphen"));
        Assert.False(PushRelayProtocol.IsKeyId(new string('a', 41)));
        Assert.True(PushRelayProtocol.IsNonce("AbCdEf0123456789_-xy"));
        Assert.False(PushRelayProtocol.IsNonce("too-short"));
        Assert.False(PushRelayProtocol.IsNonce("has space 0123456789"));
        Assert.Null(PushRelayProtocol.FromBase64("not base64!"));
    }

    [Fact]
    public void FR_KRN_NTF_09_an_endorsement_binds_the_licence_the_new_key_and_the_request()
    {
        using var current = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var nextKey = next.ExportSubjectPublicKeyInfo();
        var text = PushRelayProtocol.EndorsementToSign("acme", "acme-key-0002", nextKey, 1797000000, "nonce-0123456789ab");
        var endorsement = PushRelayProtocol.Sign(current, text);

        Assert.True(PushRelayProtocol.Verify(current.ExportSubjectPublicKeyInfo(), text, endorsement));
        Assert.False(PushRelayProtocol.Verify(current.ExportSubjectPublicKeyInfo(), PushRelayProtocol.EndorsementToSign("beta", "acme-key-0002", nextKey, 1797000000, "nonce-0123456789ab"), endorsement));
        Assert.False(PushRelayProtocol.Verify(current.ExportSubjectPublicKeyInfo(), PushRelayProtocol.EndorsementToSign("acme", "acme-key-0002", current.ExportSubjectPublicKeyInfo(), 1797000000, "nonce-0123456789ab"), endorsement));
        Assert.False(PushRelayProtocol.Verify(current.ExportSubjectPublicKeyInfo(), PushRelayProtocol.EndorsementToSign("acme", "acme-key-0002", nextKey, 1797000000, "nonce-0123456789zz"), endorsement));
    }

    // ------------------------------------------------------------------ content limit (R-717, ruling 2)

    [Fact]
    public void FR_HRM_NTF_06_a_send_carries_exactly_the_five_fields_and_each_is_checked()
    {
        var ok = PushRelayContent.ParseSend(Body(Message()));
        Assert.NotNull(ok.Value);
        Assert.Equal("notifications.push.hrm.leave_request.approved", ok.Value.TitleKey);
        Assert.Equal("ur", ok.Value.Language);
        Assert.NotNull(PushRelayContent.ParseSend(Body(Message(link: null))).Value); // a link may be null, but must be named
        Assert.NotNull(PushRelayContent.ParseSend(Body(Message(link: "/people/letters?letter=" + Guid.CreateVersion7().ToString("D")))).Value); // the catalogue's one id query
        Assert.NotNull(PushRelayContent.ParseSend(Body(Message(link: "/"))).Value);

        var extra = JsonSerializer.SerializeToNode(Message())!.AsObject();
        extra["employeeName"] = "Ayesha Khan";
        extra["amount"] = "125000.00";
        var refused = PushRelayContent.ParseSend(Encoding.UTF8.GetBytes(extra.ToJsonString()));
        Assert.Null(refused.Value);
        Assert.Equal(PushRelayErrors.ContentRefused, refused.Error);
        Assert.Equal([PushRelayContent.UnknownField], refused.Problems); // the names of the extra fields are not echoed
        Assert.DoesNotContain(refused.Problems, p => p.Contains("Ayesha", StringComparison.Ordinal) || p.Contains("employeeName", StringComparison.Ordinal));

        var noLink = JsonSerializer.SerializeToNode(Message())!.AsObject();
        noLink.Remove("link");
        Assert.Contains("link", PushRelayContent.ParseSend(Encoding.UTF8.GetBytes(noLink.ToJsonString())).Problems);

        foreach (var (field, value) in new (string, JsonNode?)[]
        {
            ("notificationId", "not-a-guid"),
            ("notificationId", Guid.Empty.ToString("D")),
            ("token", "has space"),
            ("token", new string('x', 4097)),
            ("token", 42),
            ("titleKey", "Salary of Ayesha: 125000"),
            ("titleKey", "notifications.push." + new string('a', 120)),
            ("titleKey", "errors.push.x"),
            ("link", "https://evil.example/phish"),
            ("link", "//evil.example/x"),
            ("link", "/path with space"),
            ("link", "/" + new string('a', 300)),
            ("link", "/people/letters?name=Ayesha"),
            ("link", "/People/x"),
            ("link", "/x?amount=1&b=2"),
            ("link", new JsonObject { ["x"] = 1 }),
            ("language", "english"),
            ("language", "en_US"),
        })
        {
            var body = JsonSerializer.SerializeToNode(Message())!.AsObject();
            body[field] = value;
            var result = PushRelayContent.ParseSend(Encoding.UTF8.GetBytes(body.ToJsonString()));
            Assert.True(result.Value is null, $"{field} = {value} must be refused");
            Assert.Equal([field], result.Problems);
        }
    }

    [Fact]
    public void FR_HRM_NTF_06_a_body_that_is_not_one_flat_object_or_names_a_field_twice_is_refused()
    {
        Assert.Equal([PushRelayContent.NotAnObject], PushRelayContent.ParseSend("[1,2]"u8).Problems);
        Assert.Equal([PushRelayContent.NotAnObject], PushRelayContent.ParseSend("not json"u8).Problems);
        Assert.Equal([PushRelayContent.NotAnObject], PushRelayContent.ParseSend([]).Problems);
        Assert.Equal([PushRelayContent.NotAnObject], PushRelayContent.ParseSend(new byte[PushRelayProtocol.MaxBodyBytes + 1]).Problems);
        var id = Guid.CreateVersion7().ToString("D");
        var twice = $$"""{"notificationId":"{{id}}","token":"t1","token":"t2","titleKey":"notifications.push.x","link":null,"language":"en"}""";
        Assert.Contains(PushRelayContent.DuplicateField, PushRelayContent.ParseSend(Encoding.UTF8.GetBytes(twice)).Problems);
    }

    [Fact]
    public void FR_KRN_NTF_09_a_registration_names_a_licence_a_key_id_and_a_P256_key_and_a_rotation_names_both_halves()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var ok = PushRelayContent.ParseRegistration(Body(new { licence = "{}", keyId = "acme-key-0001", publicKey }));
        Assert.NotNull(ok.Value);
        Assert.Null(ok.Value.ReplacesKeyId);
        Assert.NotNull(PushRelayContent.ParseRegistration(Body(new { licence = "{}", keyId = "acme-key-0002", publicKey, replacesKeyId = "acme-key-0001", endorsement = Convert.ToBase64String(new byte[64]) })).Value);
        Assert.Equal(["replacesKeyId"], PushRelayContent.ParseRegistration(Body(new { licence = "{}", keyId = "acme-key-0002", publicKey, replacesKeyId = "acme-key-0001" })).Problems);
        Assert.Equal(["publicKey"], PushRelayContent.ParseRegistration(Body(new { licence = "{}", keyId = "acme-key-0002", publicKey = "AAAA" })).Problems);
        Assert.Equal([PushRelayContent.UnknownField], PushRelayContent.ParseRegistration(Body(new { licence = "{}", keyId = "acme-key-0002", publicKey, tenant = "beta" })).Problems);
    }

    // ------------------------------------------------------------------ rules (ruling 3)

    [Fact]
    public void FR_KRN_NTF_09_the_time_window_keys_licences_and_limits_decide_without_defaults()
    {
        Assert.True(PushRelayRules.IsFresh(Now.ToUnixTimeSeconds() - 300, Now, 300));
        Assert.True(PushRelayRules.IsFresh(Now.ToUnixTimeSeconds() + 300, Now, 300));
        Assert.False(PushRelayRules.IsFresh(Now.ToUnixTimeSeconds() - 301, Now, 300));
        Assert.False(PushRelayRules.IsFresh(Now.ToUnixTimeSeconds() + 301, Now, 300));

        Assert.Null(PushRelayRules.KeyRefusal(null, null, Now));
        Assert.Null(PushRelayRules.KeyRefusal(null, Now.AddSeconds(1), Now)); // in the overlap window
        Assert.Equal(PushRelayErrors.KeyRevoked, PushRelayRules.KeyRefusal(null, Now, Now)); // the window is over
        Assert.Equal(PushRelayErrors.KeyRevoked, PushRelayRules.KeyRefusal(Now.AddDays(-1), null, Now));
        Assert.Equal(TimeSpan.FromHours(1), PushRelayRules.KeyOverlap);
        Assert.True(PushRelayRules.MayUseRelay("on_prem"));
        Assert.False(PushRelayRules.MayUseRelay("saas"));
        Assert.False(PushRelayRules.MayUseRelay(null));

        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        Assert.Null(PushRelayRules.LicenceRefusal(false, true, today, Now)); // the last day still sends
        Assert.Null(PushRelayRules.LicenceRefusal(false, true, null, Now));
        Assert.Equal(PushRelayErrors.LicenceExpired, PushRelayRules.LicenceRefusal(false, true, today.AddDays(-1), Now));
        Assert.Equal(PushRelayErrors.NotLicensed, PushRelayRules.LicenceRefusal(false, false, null, Now));
        Assert.Equal(PushRelayErrors.LicenceBlocked, PushRelayRules.LicenceRefusal(true, true, null, Now)); // a block wins over everything

        Assert.Null(PushRelayRules.Limits(null, null, null, 1000)); // unset = refuse
        Assert.Null(PushRelayRules.Limits(null, null, 60, null));
        Assert.Equal((60, 1000), PushRelayRules.Limits(null, null, 60, 1000));
        Assert.Equal((600, 1000), PushRelayRules.Limits(600, null, 60, 1000)); // a licence's raised limit wins over the setting
        Assert.Equal((600, 50000), PushRelayRules.Limits(600, 50000, null, null));
    }

    [Fact]
    public void FR_KRN_NTF_09_a_send_follows_the_vendors_own_record_the_signing_key_and_the_age_of_the_last_check()
    {
        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        PushRelayLicenceState State(bool keyOk = true, int version = 2, DateTimeOffset? checkedAt = null, int? issued = null, bool? issuedAddon = null, DateOnly? issuedEnds = null,
            DateOnly? ends = null) =>
            new(false, keyOk, version, true, ends, checkedAt ?? Now.AddDays(-1), issued, issuedAddon, issuedEnds);

        Assert.Null(PushRelayRules.SendRefusal(State(), Now));
        Assert.Null(PushRelayRules.SendRefusal(State(issued: 2, issuedAddon: true), Now));
        Assert.Equal(PushRelayErrors.LicenceInvalid, PushRelayRules.SendRefusal(State(keyOk: false), Now)); // the vendor key was revoked
        Assert.Equal(PushRelayErrors.LicenceStale, PushRelayRules.SendRefusal(State(issued: 3), Now)); // the vendor issued a newer licence
        Assert.Equal(PushRelayErrors.LicenceStale, PushRelayRules.SendRefusal(State(checkedAt: Now - PushRelayRules.LicenceMaxAge - TimeSpan.FromSeconds(1)), Now));
        Assert.Null(PushRelayRules.SendRefusal(State(checkedAt: Now - PushRelayRules.LicenceMaxAge), Now));
        Assert.Equal(PushRelayErrors.NotLicensed, PushRelayRules.SendRefusal(State(issued: 2, issuedAddon: false), Now)); // the vendor's record lacks the add-on
        Assert.Equal(PushRelayErrors.LicenceExpired, PushRelayRules.SendRefusal(State(issued: 2, issuedEnds: today.AddDays(-1), ends: today.AddYears(1)), Now)); // the earlier end wins
        Assert.Equal(PushRelayErrors.LicenceBlocked, PushRelayRules.SendRefusal(State(keyOk: false) with { Blocked = true }, Now));
    }

    [Fact]
    public void FR_KRN_NTF_09_windows_start_on_the_utc_minute_and_day_and_say_how_long_to_wait()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.Zero), PushRelayWindows.StartOf(PushRelayWindows.Minute, Now));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero), PushRelayWindows.StartOf(PushRelayWindows.Day, Now.ToOffset(TimeSpan.FromHours(5))));
        Assert.Equal(45, PushRelayWindows.SecondsLeft(PushRelayWindows.Minute, Now));
        Assert.Equal((int)(TimeSpan.FromDays(1) - new TimeSpan(10, 30, 15)).TotalSeconds, PushRelayWindows.SecondsLeft(PushRelayWindows.Day, Now));
        Assert.True(PushRelayOutcomes.IsFinal(PushRelayOutcomes.Delivered));
        Assert.False(PushRelayOutcomes.IsFinal(PushRelayOutcomes.Retry));
        Assert.Equal("rate_limited", PushRelayService.RefusalCode(PushRelayErrors.RateLimited));
    }

    [Fact]
    public void FR_KRN_NTF_09_settings_without_a_value_stay_unset()
    {
        Assert.Null(PushRelayOptions.Positive(null));
        Assert.Null(PushRelayOptions.Positive("0"));
        Assert.Null(PushRelayOptions.Positive("-5"));
        Assert.Null(PushRelayOptions.Positive("ten"));
        Assert.Equal(60, PushRelayOptions.Positive("60"));
    }

    // ------------------------------------------------------------------ FCM adapter (R-777)

    [Fact]
    public void FR_KRN_NTF_08_fcm_answers_map_to_delivered_unregistered_invalid_or_retry()
    {
        Assert.Equal(PushDelivery.Unregistered, FcmPushProvider.Map(HttpStatusCode.NotFound, "UNREGISTERED"));
        Assert.Equal(PushDelivery.Retry, FcmPushProvider.Map(HttpStatusCode.NotFound, null)); // review L4: no FCM code, no token ended
        Assert.Equal(PushDelivery.InvalidToken, FcmPushProvider.Map(HttpStatusCode.BadRequest, "INVALID_ARGUMENT"));
        Assert.Equal(PushDelivery.InvalidToken, FcmPushProvider.Map(HttpStatusCode.Forbidden, "SENDER_ID_MISMATCH"));
        Assert.Equal(PushDelivery.Busy, FcmPushProvider.Map(HttpStatusCode.TooManyRequests, "QUOTA_EXCEEDED")); // S1.76c H1: a limit, no try is counted
        Assert.Equal(PushDelivery.Busy, FcmPushProvider.Map(HttpStatusCode.TooManyRequests, null));
        Assert.Equal(PushDelivery.Retry, FcmPushProvider.Map(HttpStatusCode.ServiceUnavailable, "UNAVAILABLE"));
        Assert.Equal(PushDelivery.Retry, FcmPushProvider.Map(HttpStatusCode.Unauthorized, "THIRD_PARTY_AUTH_ERROR"));
        Assert.Equal(PushDelivery.Retry, FcmPushProvider.Map(HttpStatusCode.InternalServerError, null));
    }

    [Fact]
    public async Task FR_KRN_NTF_08_the_adapter_sends_only_the_three_values_with_a_token_minted_from_the_secret_store_key()
    {
        using var rsa = RSA.Create(2048);
        var secrets = new Secrets { ["fcm/key"] = KeyFile(rsa, "push@test-project.iam.gserviceaccount.com") };
        var clock = new Clock(Now);
        var fake = new FakeGoogle();
        using var provider = new FcmPushProvider(Fcm("fcm/key"), secrets, clock, fake);

        var result = await provider.SendAsync(new PushMessage("device-token-1", "notifications.push.hrm.leave_request.approved", "/leave/1", "ur"), TestContext.Current.CancellationToken);
        Assert.Equal(PushDelivery.Delivered, result);
        Assert.Single(fake.TokenRequests);
        var send = Assert.Single(fake.Sends);
        Assert.Equal("https://fcm.googleapis.com/v1/projects/test-project/messages:send", send.Uri);
        Assert.Equal("Bearer access-1", send.Authorization);
        var message = JsonNode.Parse(send.Body)!["message"]!.AsObject();
        Assert.Equal("device-token-1", message["token"]!.GetValue<string>());
        Assert.Equal(["language", "link", "titleKey"], message["data"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Null(message["notification"]); // data only: the phone writes the alert from its own catalogue

        // The assertion is an RS256 JWT of the service account for Google's token endpoint, verifiable with the key's public half.
        var assertion = fake.TokenRequests[0]["assertion"];
        var parts = assertion.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var claims = JsonNode.Parse(FromBase64Url(parts[1]))!.AsObject();
        Assert.Equal("push@test-project.iam.gserviceaccount.com", claims["iss"]!.GetValue<string>());
        Assert.Equal("https://oauth2.googleapis.com/token", claims["aud"]!.GetValue<string>());
        Assert.Equal("https://www.googleapis.com/auth/firebase.messaging", claims["scope"]!.GetValue<string>());
        Assert.Equal(3600, claims["exp"]!.GetValue<long>() - claims["iat"]!.GetValue<long>());

        // The access token is reused; a key changed in the secret store is read within the check interval and a new token is minted.
        await provider.SendAsync(new PushMessage("device-token-2", "notifications.push.x", null, "en"), TestContext.Current.CancellationToken);
        Assert.Single(fake.TokenRequests);
        Assert.False(JsonNode.Parse(fake.Sends[1].Body)!["message"]!["data"]!.AsObject().ContainsKey("link"));
        using var rotated = RSA.Create(2048);
        secrets["fcm/key"] = KeyFile(rotated, "push@test-project.iam.gserviceaccount.com");
        clock.Now = Now + FcmPushProvider.CredentialCheck;
        await provider.SendAsync(new PushMessage("device-token-3", "notifications.push.x", null, "en"), TestContext.Current.CancellationToken);
        Assert.Equal(2, fake.TokenRequests.Count);
        Assert.Equal("Bearer access-2", fake.Sends[2].Authorization);
    }

    [Fact]
    public async Task FR_KRN_NTF_08_provider_errors_and_a_missing_key_are_answered_without_the_token_and_a_refused_access_token_is_renewed()
    {
        using var rsa = RSA.Create(2048);
        var secrets = new Secrets { ["fcm/key"] = KeyFile(rsa, "push@test-project.iam.gserviceaccount.com") };
        var fake = new FakeGoogle();
        using var provider = new FcmPushProvider(Fcm("fcm/key"), secrets, new Clock(Now), fake);
        var ct = TestContext.Current.CancellationToken;

        fake.Next = (HttpStatusCode.NotFound, """{"error":{"code":404,"status":"NOT_FOUND","message":"Requested entity was not found: secret-device-token","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""");
        Assert.Equal(PushDelivery.Unregistered, await provider.SendAsync(new PushMessage("secret-device-token", "notifications.push.x", null, "en"), ct));
        fake.Next = (HttpStatusCode.Unauthorized, """{"error":{"code":401,"status":"UNAUTHENTICATED"}}""");
        Assert.Equal(PushDelivery.Retry, await provider.SendAsync(new PushMessage("t", "notifications.push.x", null, "en"), ct));
        await provider.SendAsync(new PushMessage("t", "notifications.push.x", null, "en"), ct);
        Assert.Equal(2, fake.TokenRequests.Count); // the refused access token was dropped and a new one minted
        fake.Throw = true;
        Assert.Equal(PushDelivery.Retry, await provider.SendAsync(new PushMessage("t", "notifications.push.x", null, "en"), ct)); // a network failure is a retry, never an exception

        using var empty = new FcmPushProvider(Fcm("fcm/missing"), secrets, new Clock(Now), new FakeGoogle());
        Assert.Equal(PushDelivery.Retry, await empty.SendAsync(new PushMessage("t", "notifications.push.x", null, "en"), ct)); // no key: nothing sent, tried later
        Assert.Null(FcmOptions.From("project", " ", "https://oauth2.googleapis.com/token", "https://fcm.googleapis.com", "scope"));
        Assert.Null(FcmOptions.From("project", "ref", "http://oauth2.googleapis.com/token", "https://fcm.googleapis.com", "scope")); // https only
        Assert.Null(FcmOptions.From("project", "ref", "https://oauth2.googleapis.com/token", null, "scope")); // no default address
        Assert.Throws<InvalidDataException>(() => FcmPushProvider.Assertion("{}", Now, Fcm("fcm/key")));
    }

    /// <summary>The adapter's settings as the runbook gives them (Google's addresses are settings, never product code: NFR-21).</summary>
    private static FcmOptions Fcm(string credentialRef) =>
        FcmOptions.From("test-project", credentialRef, "https://oauth2.googleapis.com/token", "https://fcm.googleapis.com", "https://www.googleapis.com/auth/firebase.messaging")!;

    private static string KeyFile(RSA rsa, string email) => new JsonObject
    {
        ["type"] = "service_account",
        ["project_id"] = "test-project",
        ["private_key_id"] = "k1",
        ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
        ["client_email"] = email,
        ["token_uri"] = "https://attacker.example/token", // never followed: the assertion only goes to Google's endpoint
    }.ToJsonString();

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }

    private sealed class Secrets : Dictionary<string, string>, ISecretStore
    {
        public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => Task.FromResult(TryGetValue(reference, out var v) ? v : null);

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken)
        {
            this[reference] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Clock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now { get; set; } = now;

        public DateTimeOffset UtcNow => Now;
    }

    /// <summary>Google's token endpoint and FCM in one handler: tokens access-1, access-2…; sends answer <see cref="Next"/> once, else 200.</summary>
    private sealed class FakeGoogle : HttpMessageHandler
    {
        public List<Dictionary<string, string>> TokenRequests { get; } = [];

        public List<(string Uri, string? Authorization, string Body)> Sends { get; } = [];

        public (HttpStatusCode Status, string Body)? Next { get; set; }

        public bool Throw { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw new HttpRequestException("connection refused");
            }

            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.Host == "oauth2.googleapis.com")
            {
                TokenRequests.Add(body.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1])));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"access_token":"access-{{TokenRequests.Count}}","expires_in":3599,"token_type":"Bearer"}""") };
            }

            Sends.Add((request.RequestUri.ToString(), request.Headers.Authorization?.ToString(), body));
            if (Next is { } next)
            {
                Next = null;
                return new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"name":"projects/test-project/messages/1"}""") };
        }
    }
}
