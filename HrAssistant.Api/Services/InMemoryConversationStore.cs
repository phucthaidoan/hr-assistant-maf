using Microsoft.Extensions.Caching.Memory;

namespace HrAssistant.Api.Services;

/// <summary>IMemoryCache-backed IConversationStore, sliding 30-minute expiry. Demo-scale: state
/// lives in this process's memory only, so it doesn't survive a restart or work across multiple
/// deployed instances — acceptable for a portfolio demo, called out explicitly rather than
/// silently assumed, matching the README's existing honesty about F1-tier limitations.</summary>
public sealed class InMemoryConversationStore : IConversationStore
{
    private static readonly TimeSpan SlidingExpiration = TimeSpan.FromMinutes(30);
    private readonly IMemoryCache _cache;

    public InMemoryConversationStore(IMemoryCache cache)
    {
        _cache = cache;
    }

    public ConversationState? Get(string conversationId) =>
        _cache.TryGetValue(conversationId, out ConversationState? state) ? state : null;

    public void Save(string conversationId, ConversationState state) =>
        _cache.Set(conversationId, state, SlidingExpiration);
}
