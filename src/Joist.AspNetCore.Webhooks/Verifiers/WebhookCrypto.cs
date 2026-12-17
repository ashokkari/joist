using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Joist.AspNetCore.Webhooks.Verifiers;

/// <summary>HMAC helpers shared by the verifiers. All comparisons take constant time.</summary>
internal static class WebhookCrypto
{
    public static byte[] Hmac(HmacAlgorithm algorithm, byte[] key, ReadOnlySpan<byte> data) => algorithm switch
    {
        HmacAlgorithm.Sha1 => HMACSHA1.HashData(key, data),
        HmacAlgorithm.Sha256 => HMACSHA256.HashData(key, data),
        HmacAlgorithm.Sha384 => HMACSHA384.HashData(key, data),
        HmacAlgorithm.Sha512 => HMACSHA512.HashData(key, data),
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
    };

    public static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    /// <summary>Joins UTF-8 text and the raw body without decoding the body.</summary>
    public static byte[] Concat(string prefix, ReadOnlySpan<byte> body, string suffix = "")
    {
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var suffixBytes = Encoding.UTF8.GetBytes(suffix);
        var result = new byte[prefixBytes.Length + body.Length + suffixBytes.Length];
        prefixBytes.CopyTo(result, 0);
        body.CopyTo(result.AsSpan(prefixBytes.Length));
        suffixBytes.CopyTo(result, prefixBytes.Length + body.Length);
        return result;
    }

    /// <summary>Compares a hex or base64 signature from a header with the expected bytes.</summary>
    public static bool Matches(string? provided, byte[] expected, SignatureEncoding encoding)
    {
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        byte[] actual;
        try
        {
            actual = encoding == SignatureEncoding.Hex ? Convert.FromHexString(provided) : Convert.FromBase64String(provided);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool TryParseUnixSeconds(string? value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds < 0 || seconds > 253402300799)
        {
            return false;
        }

        timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    public static WebhookVerificationResult? CheckTimestamp(DateTimeOffset timestamp, DateTimeOffset now, TimeSpan tolerance) =>
        (now - timestamp).Duration() > tolerance
            ? WebhookVerificationResult.Fail(WebhookFailureReason.TimestampOutOfRange,
                $"The signed timestamp {timestamp:u} is more than {tolerance.TotalSeconds:0} seconds from the current time.")
            : null;

    public static WebhookVerificationResult NoSecret() =>
        WebhookVerificationResult.Fail(WebhookFailureReason.NoSecret, "No signing secret is configured.");

    public static WebhookVerificationResult Missing(string header) =>
        WebhookVerificationResult.Fail(WebhookFailureReason.MissingSignature, $"The '{header}' header is missing.");

    public static WebhookVerificationResult Invalid() =>
        WebhookVerificationResult.Fail(WebhookFailureReason.InvalidSignature, "The signature doesn't match.");
}
