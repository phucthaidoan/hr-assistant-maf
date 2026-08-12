namespace HrAssistant.Api.Models;

/// <summary>Incoming request body for POST /api/ask. ConversationId is omitted/null on the first
/// turn of a conversation; pass back the ConversationId a prior AskResult returned to continue
/// it (POLICY-branch questions only — see RagOrchestrator).</summary>
public sealed record AskRequest(string Question, string UserId, string Department, string? ConversationId = null);

/// <summary>One policy document/section a chunk of the answer was grounded in.</summary>
public sealed record SourceCitation(string Document, string Section);

/// <summary>Result returned to the caller: the grounded answer, the sources it came from, and
/// (POLICY-branch questions only) a ConversationId to pass back for a threaded follow-up.</summary>
public sealed record AskResult(string Answer, IReadOnlyList<SourceCitation> Sources, string? ConversationId = null);
