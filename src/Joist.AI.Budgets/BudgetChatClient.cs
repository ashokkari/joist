using System.Runtime.CompilerServices;
using Joist.AI.Budgets.Internal;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Joist.AI.Budgets;

/// <summary>
/// An <see cref="IChatClient"/> middleware that checks each call against budgets and call limits before
/// sending it, and records its tokens and cost afterwards. Add it with
/// <see cref="AIBudgetServiceCollectionExtensions.UseJoistBudgets"/>.
/// </summary>
public sealed class BudgetChatClient : DelegatingChatClient
{
    private readonly AIBudgetEngine _engine;

    /// <summary>Creates the client without dependency injection, for example in a console app or a test.</summary>
    /// <param name="innerClient">The client to send calls to.</param>
    /// <param name="options">Prices, budgets and limits.</param>
    /// <param name="store">Budget counters. Share one store between clients that share budgets. Default: a new in-memory store.</param>
    /// <param name="logger">Receives warnings and budget alerts.</param>
    public BudgetChatClient(IChatClient innerClient, AIBudgetOptions options, IAIUsageStore? store = null, ILogger? logger = null)
        : this(innerClient, new AIBudgetEngine(options, store ?? new InMemoryAIUsageStore(), null, logger))
    {
    }

    internal BudgetChatClient(IChatClient innerClient, AIBudgetEngine engine)
        : base(innerClient)
    {
        _engine = engine;
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var lease = await _engine.BeginAsync(messages, options, InnerClient.GetService<ChatClientMetadata>(), streaming: false, cancellationToken).ConfigureAwait(false);

        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(messages, lease.Options, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await _engine.FailAsync(lease).ConfigureAwait(false);
            throw;
        }

        await _engine.CompleteAsync(lease, response.Usage, response.ModelId, response.Text.Length).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var lease = await _engine.BeginAsync(messages, options, InnerClient.GetService<ChatClientMetadata>(), streaming: true, cancellationToken).ConfigureAwait(false);

        IAsyncEnumerator<ChatResponseUpdate> updates;
        try
        {
            updates = base.GetStreamingResponseAsync(messages, lease.Options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch
        {
            await _engine.FailAsync(lease).ConfigureAwait(false);
            throw;
        }

        UsageDetails? usage = null;
        string? model = null;
        long characters = 0;
        var received = false;
        var complete = false;
        try
        {
            while (await updates.MoveNextAsync().ConfigureAwait(false))
            {
                var update = updates.Current;
                received = true;
                model ??= update.ModelId;
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case UsageContent u:
                            usage ??= new UsageDetails();
                            usage.Add(u.Details);
                            break;
                        case TextContent text:
                            characters += text.Text.Length;
                            break;
                        case TextReasoningContent reasoning:
                            characters += reasoning.Text.Length;
                            break;
                    }
                }

                yield return update;
            }

            complete = true;
        }
        finally
        {
            await updates.DisposeAsync().ConfigureAwait(false);

            // A stream that produced output is charged even if it failed or was abandoned part way.
            if (received)
            {
                await _engine.CompleteAsync(lease, usage, model, characters, complete).ConfigureAwait(false);
            }
            else
            {
                await _engine.FailAsync(lease).ConfigureAwait(false);
            }
        }
    }
}
