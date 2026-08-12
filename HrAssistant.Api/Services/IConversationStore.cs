using System.Text.Json;

namespace HrAssistant.Api.Services;

/// <summary>A follow-up question's search text and the serialized MAF AgentSession it should
/// resume, saved after a POLICY-branch turn.</summary>
public sealed record ConversationState(JsonElement Session, string LastQuestion);

/// <summary>Demo-scale conversation memory keyed by conversationId — explicitly not
/// multi-instance-safe (in-memory only); a real deployment would use Redis/Cosmos instead. Kept
/// as a thin interface so RagOrchestrator can be unit tested without a real cache.</summary>
public interface IConversationStore
{
    ConversationState? Get(string conversationId);

    void Save(string conversationId, ConversationState state);
}
