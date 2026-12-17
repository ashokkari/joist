using Joist.AspNetCore.Webhooks.Verifiers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Webhooks;

/// <summary>Registers webhook sources. Each source has a name that endpoints refer to.</summary>
public sealed class WebhookBuilder
{
    internal WebhookBuilder(IServiceCollection services) => Services = services;

    /// <summary>The service collection.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Changes settings shared by all sources.</summary>
    public WebhookBuilder Configure(Action<WebhookOptions> configure)
    {
        Services.Configure(configure);
        return this;
    }

    /// <summary>Adds a source with any verifier, including your own.</summary>
    public WebhookBuilder Add(string name, IWebhookSignatureVerifier verifier, Action<WebhookSourceOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(verifier);
        Services.Configure<WebhookOptions>(o =>
        {
            var source = new WebhookSourceOptions(name, verifier);
            configure?.Invoke(source);
            o.Sources[name] = source;
        });
        return this;
    }

    /// <summary>Stripe: <c>Stripe-Signature</c>, with the endpoint's signing secret (<c>whsec_...</c>).</summary>
    public WebhookBuilder AddStripe(string name, string? secret) => AddStripe(name, WithSecret(secret));

    /// <summary>Stripe, with full control over the source settings.</summary>
    public WebhookBuilder AddStripe(string name, Action<WebhookSourceOptions> configure) => Add(name, new StripeWebhookVerifier(), configure);

    /// <summary>GitHub: <c>X-Hub-Signature-256</c>, with the webhook's secret.</summary>
    public WebhookBuilder AddGitHub(string name, string? secret) => AddGitHub(name, WithSecret(secret));

    /// <summary>GitHub, with full control over the source settings.</summary>
    public WebhookBuilder AddGitHub(string name, Action<WebhookSourceOptions> configure) => Add(name, new GitHubWebhookVerifier(), configure);

    /// <summary>Shopify: <c>X-Shopify-Hmac-Sha256</c>, with the app's client secret.</summary>
    public WebhookBuilder AddShopify(string name, string? secret) => AddShopify(name, WithSecret(secret));

    /// <summary>Shopify, with full control over the source settings.</summary>
    public WebhookBuilder AddShopify(string name, Action<WebhookSourceOptions> configure) => Add(name, new ShopifyWebhookVerifier(), configure);

    /// <summary>Slack: <c>X-Slack-Signature</c>, with the app's signing secret.</summary>
    public WebhookBuilder AddSlack(string name, string? secret) => AddSlack(name, WithSecret(secret));

    /// <summary>Slack, with full control over the source settings.</summary>
    public WebhookBuilder AddSlack(string name, Action<WebhookSourceOptions> configure) => Add(name, new SlackWebhookVerifier(), configure);

    /// <summary>Twilio: <c>X-Twilio-Signature</c>, with the account's auth token.</summary>
    public WebhookBuilder AddTwilio(string name, string? authToken) => AddTwilio(name, WithSecret(authToken));

    /// <summary>Twilio, with full control over the source settings.</summary>
    public WebhookBuilder AddTwilio(string name, Action<WebhookSourceOptions> configure) => Add(name, new TwilioWebhookVerifier(), configure);

    /// <summary>
    /// Standard Webhooks (Svix, Clerk, Resend and others): <c>webhook-signature</c> or
    /// <c>svix-signature</c>, with the endpoint's <c>whsec_...</c> secret.
    /// </summary>
    public WebhookBuilder AddStandardWebhooks(string name, string? secret) => AddStandardWebhooks(name, WithSecret(secret));

    /// <summary>Standard Webhooks, with full control over the source settings.</summary>
    public WebhookBuilder AddStandardWebhooks(string name, Action<WebhookSourceOptions> configure) => Add(name, new StandardWebhooksVerifier(), configure);

    /// <summary>Any HMAC scheme: choose the header, hash, encoding, prefix and timestamp.</summary>
    public WebhookBuilder AddHmac(string name, Action<HmacSignatureOptions> signature, Action<WebhookSourceOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var options = new HmacSignatureOptions();
        signature(options);
        return Add(name, new HmacWebhookVerifier(options), configure);
    }

    private static Action<WebhookSourceOptions> WithSecret(string? secret) => o =>
    {
        if (!string.IsNullOrWhiteSpace(secret))
        {
            o.Secrets.Add(secret);
        }
    };
}

/// <summary>Fails at startup, rather than at the first webhook, when a source has no way to get a secret.</summary>
internal sealed class WebhookOptionsValidator : IValidateOptions<WebhookOptions>
{
    public ValidateOptionsResult Validate(string? name, WebhookOptions options)
    {
        var failures = options.Sources.Values
            .Where(s => s.SecretResolver is null && s.Secrets.TrueForAll(string.IsNullOrWhiteSpace))
            .Select(s => $"The webhook source '{s.Name}' has no signing secret. Pass one when adding it, add it to Secrets, or set SecretResolver.")
            .ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
