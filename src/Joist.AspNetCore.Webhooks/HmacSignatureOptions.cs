namespace Joist.AspNetCore.Webhooks;

/// <summary>The hash used by an HMAC signature.</summary>
public enum HmacAlgorithm
{
    /// <summary>HMAC-SHA1. Only for providers that still require it.</summary>
    Sha1,

    /// <summary>HMAC-SHA256, the most common choice.</summary>
    Sha256,

    /// <summary>HMAC-SHA384.</summary>
    Sha384,

    /// <summary>HMAC-SHA512.</summary>
    Sha512,
}

/// <summary>How the signature is written in its header.</summary>
public enum SignatureEncoding
{
    /// <summary>Hexadecimal, in either case.</summary>
    Hex,

    /// <summary>Standard base64.</summary>
    Base64,
}

/// <summary>Settings for a generic HMAC signature scheme, used with <see cref="Verifiers.HmacWebhookVerifier"/>.</summary>
public sealed class HmacSignatureOptions
{
    /// <summary>The header that carries the signature. Default <c>X-Signature</c>.</summary>
    public string SignatureHeader { get; set; } = "X-Signature";

    /// <summary>The hash. Default SHA-256.</summary>
    public HmacAlgorithm Algorithm { get; set; } = HmacAlgorithm.Sha256;

    /// <summary>How the signature is encoded. Default hex.</summary>
    public SignatureEncoding Encoding { get; set; } = SignatureEncoding.Hex;

    /// <summary>Text before the signature in the header, such as <c>sha256=</c>. Default none.</summary>
    public string? Prefix { get; set; }

    /// <summary>
    /// The header with a Unix timestamp (seconds) that is part of the signed content. When set, the
    /// timestamp is required and checked against the tolerance. Default none.
    /// </summary>
    public string? TimestampHeader { get; set; }

    /// <summary>
    /// The header with the delivery's unique id, used to detect duplicates. Default none, in which
    /// case the signature itself is used to detect replays.
    /// </summary>
    public string? EventIdHeader { get; set; }

    /// <summary>
    /// Builds the signed text from the timestamp (null without <see cref="TimestampHeader"/>) and the
    /// raw body. Default: the body alone, or <c>{timestamp}.{body}</c> with a timestamp.
    /// </summary>
    public Func<string?, ReadOnlyMemory<byte>, byte[]>? SignedContent { get; set; }

    /// <summary>When true, the secret is base64 and is decoded before use. Default false (UTF-8).</summary>
    public bool SecretIsBase64 { get; set; }
}
