using Azure;
using FluentAssertions;
using HrAssistant.Api.Agents;
using HrAssistant.Api.Services;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Moq;

namespace HrAssistant.Api.Tests;

/// <summary>
/// The two AI-failure-mode tests called out in the build guide:
///  1. Grounding actually blocks ungrounded answers (never calls the Answer agent with empty retrieval).
///  2. The Polly retry policy actually retries on a simulated Azure OpenAI 429.
///
/// Both mock ISearchService/IEmbeddingService directly, and build an HrAgentSet where the Router
/// and Verifier agents are stubbed to always route POLICY / always verify true (so these tests
/// exercise only the behavior they're named for), while the Answer agent's underlying IChatClient
/// is the Moq double under test — wrapped with .AsAIAgent(...) into a real ChatClientAgent, so
/// RagOrchestrator runs the exact same agent.RunAsync code path here as it does against real
/// Azure OpenAI. Doesn't rely on Azure OpenAI/Azure AI Search and doesn't burn API quota.
///
/// The mocked chat response is the structured JSON RagOrchestrator actually expects back
/// ({"answer": ..., "usedChunkIndices": [...]}), so test 2 also exercises the index-to-source
/// mapping, not just pass-through of "the agent was called."
/// </summary>
public class RagOrchestratorTests
{
    [Fact]
    public async Task Ask_ReturnsFallback_WhenNoRelevantChunksFound()
    {
        var mockSearch = new Mock<ISearchService>();
        mockSearch
            .Setup(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SearchChunk>()); // empty results

        var mockEmbedding = new Mock<IEmbeddingService>();
        mockEmbedding
            .Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.1f, 0.2f, 0.3f]);

        var mockAnswerChatClient = new Mock<IChatClient>();
        var orchestrator = BuildOrchestrator(mockSearch.Object, mockEmbedding.Object, mockAnswerChatClient);

        var result = await orchestrator.AskAsync("What is the dress code on Mars?", "u1", "HR");

        result.Answer.Should().Contain("don't have that in the HR policy documents");
        result.Sources.Should().BeEmpty();
        mockAnswerChatClient.Verify(
            c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Never); // never even calls the Answer agent if nothing was retrieved
    }

    [Fact]
    public async Task Ask_RetriesThenSucceeds_OnSimulatedRateLimit()
    {
        var mockSearch = new Mock<ISearchService>();
        mockSearch
            .Setup(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SearchChunk("1", "PTO accrues at 1.25 days per month.", "pto-policy.docx", "Accrual") });

        var mockEmbedding = new Mock<IEmbeddingService>();
        mockEmbedding
            .Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.1f, 0.2f, 0.3f]);

        var mockAnswerChatClient = new Mock<IChatClient>();
        mockAnswerChatClient
            .SetupSequence(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(429, "Rate limited"))
            .ThrowsAsync(new RequestFailedException(429, "Rate limited"))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"answer":"Answer text","usedChunkIndices":[0]}""")));

        var orchestrator = BuildOrchestrator(mockSearch.Object, mockEmbedding.Object, mockAnswerChatClient);

        var result = await orchestrator.AskAsync("What is our PTO policy?", "u1", "HR");

        result.Answer.Should().Be("Answer text");
        result.Sources.Should().ContainSingle(s => s.Document == "pto-policy.docx" && s.Section == "Accrual");
        result.ConversationId.Should().NotBeNullOrEmpty(); // Answer-branch turns always establish a thread
        mockAnswerChatClient.Verify(
            c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3)); // 2 failures + 1 success, proves the Polly policy retried
    }

    private static RagOrchestrator BuildOrchestrator(
        ISearchService searchService,
        IEmbeddingService embeddingService,
        Mock<IChatClient> mockAnswerChatClient)
    {
        var agents = new HrAgentSet(
            Router: StubTextAgent("POLICY"),
            Answer: mockAnswerChatClient.Object.AsAIAgent(instructions: RagOrchestrator.AgentInstructions),
            Verifier: StubTextAgent("""{"verified":true}"""),
            ToolsAgent: StubTextAgent("not used in these tests"));

        var conversationStore = new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions()));

        return new RagOrchestrator(searchService, embeddingService, agents, conversationStore);
    }

    /// <summary>An agent whose underlying chat client always returns the same fixed text —
    /// stands in for the Router/Verifier/ToolsAgent in tests that aren't exercising them.</summary>
    private static ChatClientAgent StubTextAgent(string fixedResponseText)
    {
        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, fixedResponseText)));
        return mock.Object.AsAIAgent();
    }
}
