namespace Joist.AI.Budgets;

/// <summary>The price of one model, per million tokens, in whatever currency your budgets use.</summary>
/// <param name="Input">Price per million input (prompt) tokens.</param>
/// <param name="Output">Price per million output (completion) tokens, including reasoning tokens.</param>
/// <param name="CachedInput">Price per million cached input tokens. When null, cached tokens cost the same as <paramref name="Input"/>.</param>
public sealed record AIModelPrice(decimal Input, decimal Output, decimal? CachedInput = null)
{
    private const decimal Million = 1_000_000m;

    /// <summary>Calculates the cost of one call.</summary>
    /// <param name="inputTokens">All input tokens, including cached ones.</param>
    /// <param name="cachedInputTokens">How many of <paramref name="inputTokens"/> were cached.</param>
    /// <param name="outputTokens">Output tokens.</param>
    public decimal Calculate(long inputTokens, long cachedInputTokens, long outputTokens)
    {
        var cached = Math.Clamp(cachedInputTokens, 0, Math.Max(inputTokens, 0));
        var uncached = Math.Max(inputTokens, 0) - cached;
        return (uncached * Input + cached * (CachedInput ?? Input) + Math.Max(outputTokens, 0) * Output) / Million;
    }
}

/// <summary>
/// Model prices. Provider prices change, so Joist ships none: add the models you use.
/// </summary>
/// <remarks>
/// A model ID matches an entry exactly or by its longest prefix, so an entry for <c>gpt-4.1</c> also prices
/// <c>gpt-4.1-2025-04-14</c>, while an entry for <c>gpt-4.1-mini</c> wins for <c>gpt-4.1-mini-2025-04-14</c>.
/// Matching ignores case.
/// </remarks>
public sealed class AIPriceTable
{
    private readonly Dictionary<string, AIModelPrice> _prices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds or replaces a model's price, per million tokens.</summary>
    public AIPriceTable Add(string modelId, decimal input, decimal output, decimal? cachedInput = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (input < 0 || output < 0 || cachedInput < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Prices can't be negative.");
        }

        _prices[modelId.Trim()] = new AIModelPrice(input, output, cachedInput);
        return this;
    }

    /// <summary>The models that have a price.</summary>
    public IReadOnlyCollection<string> Models => _prices.Keys;

    /// <summary>Finds the price for a model ID, by exact match or longest prefix.</summary>
    public bool TryFind(string? modelId, out AIModelPrice price) => TryFind(modelId, out _, out price);

    /// <summary>Finds the price for a model ID, and the entry it matched, by exact match or longest prefix.</summary>
    internal bool TryFind(string? modelId, out string entry, out AIModelPrice price)
    {
        price = null!;
        entry = null!;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        if (_prices.TryGetValue(modelId, out var exact))
        {
            price = exact;
            entry = modelId;
            return true;
        }

        var bestLength = 0;
        foreach (var (model, candidate) in _prices)
        {
            if (model.Length > bestLength && modelId.StartsWith(model, StringComparison.OrdinalIgnoreCase))
            {
                bestLength = model.Length;
                price = candidate;
                entry = model;
            }
        }

        return bestLength > 0;
    }
}
