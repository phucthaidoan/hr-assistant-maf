using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using HrAssistant.Api.Agents;
using HrAssistant.Api.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Polly;
using Polly.Retry;

namespace HrAssistant.Api.Services;

/// <summary>
/// Orchestrates a small set of MAF agents (see HrAgentSet) per question:
///   Router classifies the question, then:
///     OFF_TOPIC       → the grounding fallback, no further agent calls at all.
///     EMPLOYEE_DATA    → ToolsAgent answers via function calling (PTO balance, policy dates).
///     POLICY (default) → the existing grounded RAG pipeline: embed → vector-search →
///                         (empty retrieval → fallback, no agent call) → Answer agent
///                         (structured JSON, citations scoped to chunks actually used) →
///                         Verifier agent re-checks the citations before the answer reaches the
///                         caller, downgrading to the fallback if it doesn't hold up.
///
/// A ConversationId establishes a threaded MAF AgentSession on the POLICY branch only: a
/// follow-up question in the same conversation skips re-classification (an isolated follow-up
/// like "What about the exception for managers?" isn't classifiable on its own) and prefixes the
/// prior question onto the retrieval embedding, since the raw follow-up alone tends to retrieve
/// poor chunks. The Answer agent itself sees the full turn history via the resumed AgentSession.
///
/// The chat calls go through ChatClientAgent.RunAsync rather than a raw IChatClient so
/// UsageLoggingChatClient (wrapped into each agent's underlying IChatClient in Program.cs)
/// actually fires and logs token usage + userId/department for every call.
/// </summary>
public sealed class RagOrchestrator : IRagOrchestrator
{
    internal const string GroundingFallbackMessage = "I don't have that in the HR policy documents.";
    private const int TopK = 3;

    public const string AgentInstructions = """
        You are an HR knowledge assistant. You are given numbered context chunks retrieved from
        official HR policy documents, and a question. Respond with JSON matching the required
        schema:
          - "answer": answer the question using ONLY the context below. If the answer is not
            contained in the context, set this to exactly: "I don't have that in the HR policy
            documents." Do not use outside knowledge, and do not guess. Be concise.
          - "usedChunkIndices": the numeric indices (shown in brackets below, e.g. "[0]") of the
            specific chunks you actually drew on to write the answer. Omit any chunk you didn't
            rely on even if it was in the context. Leave this empty for the fallback case.
        """;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly ChatResponseFormat AnswerResponseFormat = ChatResponseFormat.ForJsonSchema(
        typeof(GroundedAnswerResponse),
        JsonOptions,
        schemaName: "grounded_answer",
        schemaDescription: "A grounded answer plus the indices of the context chunks it was drawn from.");

    private static readonly ChatResponseFormat VerifierResponseFormat = ChatResponseFormat.ForJsonSchema(
        typeof(VerifierResponse),
        JsonOptions,
        schemaName: "verification",
        schemaDescription: "Whether an answer's claims are actually supported by its cited source text.");

    private readonly ISearchService _searchService;
    private readonly IEmbeddingService _embeddingService;
    private readonly HrAgentSet _agents;
    private readonly IConversationStore _conversationStore;
    private readonly ILogger<RagOrchestrator> _logger;
    private readonly AsyncRetryPolicy<AgentResponse> _retryPolicy;

    public RagOrchestrator(
        ISearchService searchService,
        IEmbeddingService embeddingService,
        HrAgentSet agents,
        IConversationStore conversationStore,
        ILogger<RagOrchestrator>? logger = null)
    {
        _searchService = searchService;
        _embeddingService = embeddingService;
        _agents = agents;
        _conversationStore = conversationStore;
        _logger = logger ?? NullLogger<RagOrchestrator>.Instance;

        // 3 retries, exponential backoff, retrying on 429 (rate limit) / transient RequestFailedException.
        // Applied to the Answer agent call only, since that's the call whose output the Verifier
        // and the caller both depend on; Router/Verifier/ToolsAgent calls are unretried in this
        // round, a deliberate scope simplification.
        _retryPolicy = Policy<AgentResponse>
            .Handle<RequestFailedException>(ex => ex.Status == 429 || ex.Status >= 500)
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: attempt => TimeSpan.FromMilliseconds(Math.Pow(2, attempt) * 50),
                onRetry: (outcome, delay, attempt, _) =>
                    _logger.LogWarning(
                        outcome.Exception,
                        "Azure OpenAI chat call failed on attempt {Attempt}; retrying in {Delay}",
                        attempt,
                        delay));
    }

    public async Task<AskResult> AskAsync(
        string question,
        string userId,
        string department,
        string? conversationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);

        var conversation = string.IsNullOrWhiteSpace(conversationId) ? null : _conversationStore.Get(conversationId);

        var classification = conversation is not null
            ? "POLICY" // already an established policy conversation — see class doc-comment
            : await ClassifyAsync(question, cancellationToken);

        if (classification == "OFF_TOPIC")
        {
            _logger.LogInformation(
                "Router classified question as OFF_TOPIC for UserId={UserId} Department={Department}; returning grounding fallback with no further agent calls",
                userId,
                department);
            return new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>());
        }

        if (classification == "EMPLOYEE_DATA")
        {
            var toolAnswer = await AnswerWithToolsAsync(question, userId, cancellationToken);
            return new AskResult(toolAnswer, Array.Empty<SourceCitation>());
        }

        return await AnswerPolicyQuestionAsync(question, userId, department, conversationId, conversation, cancellationToken);
    }

    private async Task<AskResult> AnswerPolicyQuestionAsync(
        string question,
        string userId,
        string department,
        string? conversationId,
        ConversationState? conversation,
        CancellationToken cancellationToken)
    {
        var searchText = conversation is not null ? $"{conversation.LastQuestion} {question}" : question;
        var questionEmbedding = await _embeddingService.GenerateEmbeddingAsync(searchText, cancellationToken);
        var chunks = await _searchService.SearchAsync(questionEmbedding, TopK, cancellationToken);

        if (chunks.Count == 0)
        {
            _logger.LogInformation(
                "No relevant HR policy chunks found for UserId={UserId} Department={Department}; returning grounding fallback",
                userId,
                department);
            return new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>());
        }

        var promptText = $"Context:\n{BuildContext(chunks)}\n\nQuestion: {question}";

        var session = conversation is not null
            ? await _agents.Answer.DeserializeSessionAsync(conversation.Session, null, cancellationToken)
            : await _agents.Answer.CreateSessionAsync(cancellationToken);

        var runOptions = new ChatClientAgentRunOptions(new ChatOptions
        {
            ResponseFormat = AnswerResponseFormat,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["userId"] = userId,
                ["department"] = department
            }
        });

        var response = await _retryPolicy.ExecuteAsync(
            ct => _agents.Answer.RunAsync(promptText, session, runOptions, ct),
            cancellationToken);

        var result = ParseResult(response, chunks);

        if (result.Answer != GroundingFallbackMessage)
        {
            var verified = await VerifyAsync(question, result.Answer, chunks, result.Sources, cancellationToken);
            if (!verified)
            {
                _logger.LogWarning(
                    "Verifier agent rejected the Answer agent's citations for UserId={UserId} Department={Department}; downgrading to grounding fallback",
                    userId,
                    department);
                result = new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>());
            }
        }

        var newConversationId = conversationId ?? Guid.NewGuid().ToString("n");
        var serializedSession = await _agents.Answer.SerializeSessionAsync(session, null, cancellationToken);
        _conversationStore.Save(newConversationId, new ConversationState(serializedSession, question));

        return result with { ConversationId = newConversationId };
    }

    private async Task<string> ClassifyAsync(string question, CancellationToken cancellationToken)
    {
        var response = await _agents.Router.RunAsync(question, null, null, cancellationToken);
        return response.Text?.Trim().ToUpperInvariant() switch
        {
            "OFF_TOPIC" => "OFF_TOPIC",
            "EMPLOYEE_DATA" => "EMPLOYEE_DATA",
            _ => "POLICY", // safe default — unrecognized/empty classification still goes through
                            // the grounding pipeline's own "no chunks found" and citation guardrails
        };
    }

    private async Task<string> AnswerWithToolsAsync(string question, string userId, CancellationToken cancellationToken)
    {
        var prompt = $"Employee userId: {userId}\n\nQuestion: {question}";
        var response = await _agents.ToolsAgent.RunAsync(prompt, null, null, cancellationToken);
        return string.IsNullOrWhiteSpace(response.Text) ? GroundingFallbackMessage : response.Text;
    }

    private async Task<bool> VerifyAsync(
        string question,
        string answer,
        IReadOnlyList<SearchChunk> chunks,
        IReadOnlyList<SourceCitation> sources,
        CancellationToken cancellationToken)
    {
        var citedContent = chunks
            .Where(c => sources.Any(s => s.Document == c.SourceDocument && s.Section == c.SourceSection))
            .Select(c => c.Content);
        var sourceText = string.Join("\n\n---\n\n", citedContent);

        var prompt = $"Question: {question}\n\nAnswer: {answer}\n\nSource text:\n{sourceText}";
        var runOptions = new ChatClientAgentRunOptions(new ChatOptions { ResponseFormat = VerifierResponseFormat });

        var response = await _agents.Verifier.RunAsync(prompt, null, runOptions, cancellationToken);

        try
        {
            var parsed = JsonSerializer.Deserialize<VerifierResponse>(response.Text ?? "", JsonOptions);
            // Fail open on an unparsable verifier response — the JSON-schema response format
            // makes that rare, and failing closed here would make the demo fragile to a minor
            // formatting hiccup rather than a genuine citation problem.
            return parsed?.Verified ?? true;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse Verifier agent response as JSON: {RawResponse}", response.Text);
            return true;
        }
    }

    private AskResult ParseResult(AgentResponse response, IReadOnlyList<SearchChunk> chunks)
    {
        var rawJson = response.Text;
        GroundedAnswerResponse? parsed = null;
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                parsed = JsonSerializer.Deserialize<GroundedAnswerResponse>(rawJson, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse structured chat response as JSON: {RawResponse}", rawJson);
            }
        }

        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Answer))
        {
            return new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>());
        }

        var finalAnswer = parsed.Answer.Trim();
        var isFallback = finalAnswer == GroundingFallbackMessage;

        // Bounds-checked: never trust a model-reported index blindly (it could hallucinate one
        // outside the range of chunks actually retrieved).
        var sources = isFallback
            ? Array.Empty<SourceCitation>()
            : parsed.UsedChunkIndices
                .Where(i => i >= 0 && i < chunks.Count)
                .Select(i => chunks[i])
                .Select(c => new SourceCitation(c.SourceDocument, c.SourceSection))
                .Distinct()
                .ToArray();

        return new AskResult(finalAnswer, sources);
    }

    private static string BuildContext(IReadOnlyList<SearchChunk> chunks) =>
        string.Join(
            "\n\n---\n\n",
            chunks.Select((c, i) => $"[{i}] Source: {c.SourceDocument} / {c.SourceSection}\n{c.Content}"));

    internal sealed record GroundedAnswerResponse(
        [property: JsonPropertyName("answer")] string Answer,
        [property: JsonPropertyName("usedChunkIndices")] int[] UsedChunkIndices);

    internal sealed record VerifierResponse(
        [property: JsonPropertyName("verified")] bool Verified);
}
