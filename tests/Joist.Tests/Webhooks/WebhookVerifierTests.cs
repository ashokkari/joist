using System.Security.Cryptography;
using System.Text;
using Joist.AspNetCore.Webhooks;
using Joist.AspNetCore.Webhooks.Verifiers;
using Microsoft.AspNetCore.Http;

namespace Joist.Tests.Webhooks;

/// <summary>Signature checks against the examples each provider publishes in its documentation.</summary>
public class WebhookVerifierTests
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    internal static WebhookRequest Request(string body, Dictionary<string, string> headers, string url = "https://example.com/hook", string contentType = "application/json")
    {
        var dictionary = new HeaderDictionary();
        foreach (var (name, value) in headers)
        {
            dictionary[name] = value;
        }

        return new WebhookRequest("POST", new Uri(url), dictionary, Encoding.UTF8.GetBytes(body), contentType);
    }

    [Fact]
    public void GitHub_documentation_example()
    {
        var request = Request("Hello, World!", new()
        {
            ["X-Hub-Signature-256"] = "sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17",
            ["X-GitHub-Delivery"] = "72d3162e-cc78-11e3-81ab-4c9367dc0958",
        });
        var verifier = new GitHubWebhookVerifier();

        Assert.True(verifier.Verify(request, ["It's a Secret to Everybody"], DateTimeOffset.UtcNow, Tolerance).Succeeded);
        Assert.Equal(WebhookFailureReason.InvalidSignature, verifier.Verify(request, ["wrong"], DateTimeOffset.UtcNow, Tolerance).FailureReason);
        Assert.Equal("72d3162e-cc78-11e3-81ab-4c9367dc0958", verifier.GetEventId(request));
    }

    [Fact]
    public void Standard_Webhooks_reference_example_with_webhook_and_svix_headers()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1614265330);
        foreach (var prefix in new[] { "webhook-", "svix-" })
        {
            var request = Request("{\"test\": 2432232314}", new()
            {
                [prefix + "id"] = "msg_p5jXN8AQM9LWM0D4loKWxJek",
                [prefix + "timestamp"] = "1614265330",
                [prefix + "signature"] = "v1,bm9ldHUjKzFob2VudXRob2VodWUzMjRvdWVvdW9ldQo= v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=",
            });
            var verifier = new StandardWebhooksVerifier();

            var result = verifier.Verify(request, ["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"], at.AddSeconds(30), Tolerance);
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(at, result.Timestamp);
            Assert.Equal("msg_p5jXN8AQM9LWM0D4loKWxJek", verifier.GetEventId(request));
            Assert.Equal(WebhookFailureReason.TimestampOutOfRange,
                verifier.Verify(request, ["whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"], at.AddMinutes(10), Tolerance).FailureReason);
        }
    }

    [Fact]
    public void Slack_documentation_example()
    {
        const string body = "token=xyzz0WbapA4vBCDEFasx0q6G&team_id=T1DC2JH3J&team_domain=testteamnow&channel_id=G8PSS9T3V&channel_name=foobar&user_id=U2CERLKJA&user_name=roadrunner&command=%2Fwebhook-collect&text=&response_url=https%3A%2F%2Fhooks.slack.com%2Fcommands%2FT1DC2JH3J%2F397700885554%2F96rGlfmibIGlgcZRskXaIFfN&trigger_id=398738663015.47445629121.803a0bc887a14d10d2c447fce8b6703c";
        var request = Request(body, new()
        {
            ["X-Slack-Request-Timestamp"] = "1531420618",
            ["X-Slack-Signature"] = "v0=a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b503",
        }, contentType: "application/x-www-form-urlencoded");

        var at = DateTimeOffset.FromUnixTimeSeconds(1531420618);
        Assert.True(new SlackWebhookVerifier().Verify(request, ["8f742231b10e8888abcd99yyyzzz85a5"], at, Tolerance).Succeeded);
        Assert.Equal(WebhookFailureReason.TimestampOutOfRange,
            new SlackWebhookVerifier().Verify(request, ["8f742231b10e8888abcd99yyyzzz85a5"], at.AddHours(1), Tolerance).FailureReason);
    }

    [Fact]
    public void Twilio_documentation_example()
    {
        const string body = "CallSid=CA1234567890ABCDE&Caller=%2B12349013030&Digits=1234&From=%2B12349013030&To=%2B18005551212";
        var request = Request(body, new() { ["X-Twilio-Signature"] = "0/KCTR6DLpKmkAf8muzZqo1nDgQ=" },
            url: "https://mycompany.com/myapp.php?foo=1&bar=2", contentType: "application/x-www-form-urlencoded");

        Assert.True(new TwilioWebhookVerifier().Verify(request, ["12345"], DateTimeOffset.UtcNow, Tolerance).Succeeded);
        Assert.False(new TwilioWebhookVerifier().Verify(
            Request(body.Replace("1234&", "9999&"), new() { ["X-Twilio-Signature"] = "0/KCTR6DLpKmkAf8muzZqo1nDgQ=" },
                url: "https://mycompany.com/myapp.php?foo=1&bar=2", contentType: "application/x-www-form-urlencoded"),
            ["12345"], DateTimeOffset.UtcNow, Tolerance).Succeeded);
    }

    [Fact]
    public void Twilio_JSON_bodies_are_checked_with_bodySHA256()
    {
        const string body = "{\"status\":\"delivered\"}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var url = $"https://example.com/sms?bodySHA256={hash}";
        var signature = Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes("token"), Encoding.UTF8.GetBytes(url)));

        Assert.True(new TwilioWebhookVerifier().Verify(Request(body, new() { ["X-Twilio-Signature"] = signature }, url), ["token"], DateTimeOffset.UtcNow, Tolerance).Succeeded);
        Assert.False(new TwilioWebhookVerifier().Verify(Request(body + " ", new() { ["X-Twilio-Signature"] = signature }, url), ["token"], DateTimeOffset.UtcNow, Tolerance).Succeeded);
    }

    [Fact]
    public void Stripe_signatures_accept_any_v1_and_any_secret_and_check_the_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        const string body = "{\"id\":\"evt_123\",\"type\":\"payment_intent.succeeded\",\"data\":{\"object\":{\"id\":\"pi_1\"}}}";
        var header = Signatures.Stripe(body, "whsec_new", now);

        var request = Request(body, new() { ["Stripe-Signature"] = $"{header},v1=deadbeef" });
        var verifier = new StripeWebhookVerifier();

        Assert.True(verifier.Verify(request, ["whsec_old", "whsec_new"], now, Tolerance).Succeeded);
        Assert.Equal("evt_123", verifier.GetEventId(request));
        Assert.Equal(WebhookFailureReason.TimestampOutOfRange, verifier.Verify(request, ["whsec_new"], now.AddMinutes(6), Tolerance).FailureReason);
        Assert.Equal(WebhookFailureReason.InvalidSignature, verifier.Verify(request, ["whsec_old"], now, Tolerance).FailureReason);
        Assert.Equal(WebhookFailureReason.MissingSignature, verifier.Verify(Request(body, new()), ["whsec_new"], now, Tolerance).FailureReason);
        Assert.Equal(WebhookFailureReason.NoSecret, verifier.Verify(request, [], now, Tolerance).FailureReason);
    }

    [Fact]
    public void Shopify_uses_base64_and_the_webhook_id()
    {
        const string body = "{\"id\":820982911946154508}";
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes("shpss_secret"), Encoding.UTF8.GetBytes(body)));
        var request = Request(body, new() { ["X-Shopify-Hmac-Sha256"] = signature, ["X-Shopify-Webhook-Id"] = "b54557e4" });

        Assert.True(new ShopifyWebhookVerifier().Verify(request, ["shpss_secret"], DateTimeOffset.UtcNow, Tolerance).Succeeded);
        Assert.Equal("b54557e4", new ShopifyWebhookVerifier().GetEventId(request));
    }

    [Fact]
    public void Generic_HMAC_supports_prefix_encoding_algorithm_and_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var ts = now.ToUnixTimeSeconds().ToString();
        const string body = "{\"order\":42}";
        var signature = Convert.ToBase64String(HMACSHA512.HashData(Encoding.UTF8.GetBytes("k"), Encoding.UTF8.GetBytes($"{ts}.{body}")));
        var verifier = new HmacWebhookVerifier(new HmacSignatureOptions
        {
            SignatureHeader = "X-Partner-Signature",
            Algorithm = HmacAlgorithm.Sha512,
            Encoding = SignatureEncoding.Base64,
            Prefix = "sha512=",
            TimestampHeader = "X-Partner-Timestamp",
            EventIdHeader = "X-Partner-Delivery",
        });

        var request = Request(body, new() { ["X-Partner-Signature"] = "sha512=" + signature, ["X-Partner-Timestamp"] = ts, ["X-Partner-Delivery"] = "d-1" });
        Assert.True(verifier.Verify(request, ["k"], now, Tolerance).Succeeded);
        Assert.Equal("d-1", verifier.GetEventId(request));

        var noTimestamp = Request(body, new() { ["X-Partner-Signature"] = "sha512=" + signature });
        Assert.Equal(WebhookFailureReason.MissingTimestamp, verifier.Verify(noTimestamp, ["k"], now, Tolerance).FailureReason);
    }
}

/// <summary>Signs test requests the way providers do.</summary>
internal static class Signatures
{
    public static string Stripe(string body, string secret, DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds();
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}"))).ToLowerInvariant();
        return $"t={t},v1={signature}";
    }

    public static string GitHub(string body, string secret) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    public static (string Timestamp, string Signature) Slack(string body, string secret, DateTimeOffset at)
    {
        var ts = at.ToUnixTimeSeconds().ToString();
        return (ts, "v0=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"v0:{ts}:{body}"))).ToLowerInvariant());
    }
}
