using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Joist.AspNetCore.Problems;

/// <summary>Maps exception types to RFC 9457 ProblemDetails responses.</summary>
public sealed class ProblemMappingOptions
{
    internal Dictionary<Type, Func<Exception, HttpContext, ProblemDetails>> Mappings { get; } = new();

    /// <summary>
    /// Adds the exception type, message and stack trace to every problem written for an
    /// exception, mapped or not. Turn on only in Development: it exposes internals.
    /// </summary>
    public bool IncludeExceptionDetails { get; set; }

    /// <summary>
    /// Maps <typeparamref name="TException"/> and its subclasses to <paramref name="statusCode"/>.
    /// The exception message becomes the problem's <c>detail</c>, so only map exceptions whose
    /// messages are safe to show to clients.
    /// </summary>
    public ProblemMappingOptions Map<TException>(int statusCode, string? title = null)
        where TException : Exception =>
        Map<TException>((ex, _) => new ProblemDetails
        {
            Status = statusCode,
            Title = title ?? DefaultTitle(statusCode),
            Detail = ex.Message,
        });

    /// <summary>Maps <typeparamref name="TException"/> and its subclasses with a custom factory.</summary>
    public ProblemMappingOptions Map<TException>(Func<TException, HttpContext, ProblemDetails> factory)
        where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(factory);
        Mappings[typeof(TException)] = (ex, context) => factory((TException)ex, context);
        return this;
    }

    /// <summary>Removes every mapping, including the defaults.</summary>
    public ProblemMappingOptions Clear()
    {
        Mappings.Clear();
        return this;
    }

    /// <summary>
    /// The mappings registered by default. Framework exceptions such as KeyNotFoundException or
    /// ArgumentException are also thrown by bugs, so they are not mapped: that would show
    /// internal messages to clients.
    /// </summary>
    internal ProblemMappingOptions MapDefaults() => this
        .Map<BadHttpRequestException>((ex, _) => new ProblemDetails
        {
            Status = ex.StatusCode,
            Title = DefaultTitle(ex.StatusCode),
            Detail = ex.Message,
        });

    private static string? DefaultTitle(int statusCode)
    {
        var phrase = ReasonPhrases.GetReasonPhrase(statusCode);
        return phrase.Length == 0 ? null : phrase;
    }
}
