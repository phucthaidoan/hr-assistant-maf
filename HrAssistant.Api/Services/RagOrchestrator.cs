using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using HrAssistant.Api.Agents;
using HrAssistant.Api.Models;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Polly;
using Polly.Retry;

namespace HrAssistant.Api.Services;

/// <summary>
/// Orchestrates a small set of MAF agents (see HrAgentSet) per question using a compiled
/// <see cref="Workflow"/> built with <see cref="WorkflowBuilder"/> (<c>Microsoft.Agents.AI.Workflows</c>):
///   Router classifies the question (<c>AddSwitch</c>), then:
///     OFF_TOPIC        → OffTopicFallback executor (grounding fallback, no further agent calls).
///     EMPLOYEE_DATA    → ToolsAgent executor (function calling for PTO balance, policy dates).
///     POLICY (default) → RetrieveChunks → conditional <c>AddEdge</c> gate:
///                         (empty retrieval → EmptyChunksFallback, no agent call) → Answer executor
///                         (structured JSON, citations scoped to chunks actually used) →
///                         conditional <c>AddEdge</c> gate → Verifier executor (re-checks citations,
///                         downgrading to fallback on rejection) → SaveSession executor.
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
    private readonly Workflow _workflow;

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

        _workflow = BuildWorkflow();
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
        var input = new AskInput(question, userId, department, conversationId, conversation);

        await using Run run = await InProcessExecution.RunAsync(_workflow, input, cancellationToken: cancellationToken);
        var outputEvent = run.NewEvents.OfType<WorkflowOutputEvent>().LastOrDefault();
        if (outputEvent is not null && outputEvent.Is<AskResult>(out var result))
        {
            return result;
        }

        throw new InvalidOperationException("Workflow completed without producing an AskResult output.");
    }

    private Workflow BuildWorkflow()
    {
        var router = ((Func<AskInput, CancellationToken, ValueTask<RoutedAsk>>)RouteAsync)
            .BindAsExecutor("Router");
        var offTopicFallback = ((Func<RoutedAsk, AskResult>)HandleOffTopic)
            .BindAsExecutor("OffTopicFallback");
        var toolsAgent = ((Func<RoutedAsk, CancellationToken, ValueTask<AskResult>>)HandleToolsAsync)
            .BindAsExecutor("ToolsAgent");
        var retrieveChunks = ((Func<RoutedAsk, CancellationToken, ValueTask<RetrievedContext>>)RetrieveChunksAsync)
            .BindAsExecutor("RetrieveChunks");
        var emptyChunksFallback = ((Func<RetrievedContext, AskResult>)HandleEmptyChunks)
            .BindAsExecutor("EmptyChunksFallback");
        var answer = ((Func<RetrievedContext, CancellationToken, ValueTask<AnswerDraft>>)AnswerAsync)
            .BindAsExecutor("Answer");
        var verifier = ((Func<AnswerDraft, CancellationToken, ValueTask<AnswerDraft>>)VerifyDraftAsync)
            .BindAsExecutor("Verifier");
        var saveSession = ((Func<AnswerDraft, CancellationToken, ValueTask<AskResult>>)SaveSessionAsync)
            .BindAsExecutor("SaveSession");

        return new WorkflowBuilder(router)
            .AddSwitch(router, sw => sw
                .AddCase<RoutedAsk>(r => r?.Branch == "OFF_TOPIC", [offTopicFallback])
                .AddCase<RoutedAsk>(r => r?.Branch == "EMPLOYEE_DATA", [toolsAgent])
                .WithDefault([retrieveChunks]))
            .AddEdge<RetrievedContext>(retrieveChunks, emptyChunksFallback, ctx => ctx is not null && ctx.Chunks.Count == 0)
            .AddEdge<RetrievedContext>(retrieveChunks, answer, ctx => ctx is not null && ctx.Chunks.Count > 0)
            .AddEdge<AnswerDraft>(answer, saveSession, draft => draft is not null && draft.Result.Answer == GroundingFallbackMessage)
            .AddEdge<AnswerDraft>(answer, verifier, draft => draft is not null && draft.Result.Answer != GroundingFallbackMessage)
            .AddEdge(verifier, saveSession)
            .WithOutputFrom(offTopicFallback, toolsAgent, emptyChunksFallback, saveSession)
            .Build();
    }

    private async ValueTask<RoutedAsk> RouteAsync(AskInput input, CancellationToken cancellationToken)
    {
        var branch = input.ExistingConversation is not null
            ? "POLICY" // already an established policy conversation — see class doc-comment
            : await ClassifyAsync(input.Question, cancellationToken);

        return new RoutedAsk(input, branch);
    }

    private AskResult HandleOffTopic(RoutedAsk routed)
    {
        _logger.LogInformation(
            "Router classified question as OFF_TOPIC for UserId={UserId} Department={Department}; returning grounding fallback with no further agent calls",
            routed.Input.UserId,
            routed.Input.Department);

        return new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>());
    }

    private async ValueTask<AskResult> HandleToolsAsync(RoutedAsk routed, CancellationToken cancellationToken)
    {
        var toolAnswer = await AnswerWithToolsAsync(routed.Input.Question, routed.Input.UserId, cancellationToken);
        return new AskResult(toolAnswer, Array.Empty<SourceCitation>());
    }

    private async ValueTask<RetrievedContext> RetrieveChunksAsync(RoutedAsk routed, CancellationToken cancellationToken)
    {
        var searchText = routed.Input.ExistingConversation is not null
            ? $"{routed.Input.ExistingConversation.LastQuestion} {routed.Input.Question}"
            : routed.Input.Question;

        var questionEmbedding = await _embeddingService.GenerateEmbeddingAsync(searchText, cancellationToken);
        var chunks = await _searchService.SearchAsync(questionEmbedding, TopK, cancellationToken);

        return new RetrievedContext(routed.Input, chunks);
    }

    private AskResult HandleEmptyChunks(RetrievedContext ctx)
    {
        _logger.LogInformation(
            "No relevant HR policy chunks found for UserId={UserId} Department={Department}; returning grounding fallback",
            ctx.Input.UserId,
            ctx.Input.Department);

        return new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>());
    }

    private async ValueTask<AnswerDraft> AnswerAsync(RetrievedContext ctx, CancellationToken cancellationToken)
    {
        var promptText = $"Context:\n{BuildContext(ctx.Chunks)}\n\nQuestion: {ctx.Input.Question}";

        var session = ctx.Input.ExistingConversation is not null
            ? await _agents.Answer.DeserializeSessionAsync(ctx.Input.ExistingConversation.Session, null, cancellationToken)
            : await _agents.Answer.CreateSessionAsync(cancellationToken);

        var runOptions = new ChatClientAgentRunOptions(new ChatOptions
        {
            ResponseFormat = AnswerResponseFormat,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["userId"] = ctx.Input.UserId,
                ["department"] = ctx.Input.Department
            }
        });

        var response = await _retryPolicy.ExecuteAsync(
            ct => _agents.Answer.RunAsync(promptText, session, runOptions, ct),
            cancellationToken);

        var result = ParseResult(response, ctx.Chunks);
        return new AnswerDraft(ctx.Input, ctx.Chunks, session, result);
    }

    private async ValueTask<AnswerDraft> VerifyDraftAsync(AnswerDraft draft, CancellationToken cancellationToken)
    {
        var verified = await VerifyAsync(
            draft.Input.Question,
            draft.Result.Answer,
            draft.Chunks,
            draft.Result.Sources,
            cancellationToken);

        if (!verified)
        {
            _logger.LogWarning(
                "Verifier agent rejected the Answer agent's citations for UserId={UserId} Department={Department}; downgrading to grounding fallback",
                draft.Input.UserId,
                draft.Input.Department);

            return draft with { Result = new AskResult(GroundingFallbackMessage, Array.Empty<SourceCitation>()) };
        }

        return draft;
    }

    private async ValueTask<AskResult> SaveSessionAsync(AnswerDraft draft, CancellationToken cancellationToken)
    {
        var newConversationId = draft.Input.ConversationId ?? Guid.NewGuid().ToString("n");
        var serializedSession = await _agents.Answer.SerializeSessionAsync(draft.Session, null, cancellationToken);
        _conversationStore.Save(newConversationId, new ConversationState(serializedSession, draft.Input.Question));

        return draft.Result with { ConversationId = newConversationId };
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

    private sealed record AskInput(
        string Question,
        string UserId,
        string Department,
        string? ConversationId,
        ConversationState? ExistingConversation);

    private sealed record RoutedAsk(
        AskInput Input,
        string Branch);

    private sealed record RetrievedContext(
        AskInput Input,
        IReadOnlyList<SearchChunk> Chunks);

    private sealed record AnswerDraft(
        AskInput Input,
        IReadOnlyList<SearchChunk> Chunks,
        AgentSession Session,
        AskResult Result);
}
