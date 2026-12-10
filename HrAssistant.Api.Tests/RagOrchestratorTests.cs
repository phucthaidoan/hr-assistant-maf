using Azure;
using FluentAssertions;
using HrAssistant.Api.Agents;
using HrAssistant.Api.Services;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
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

    [Fact]
    public async Task Ask_ShortCircuitsToFallback_WhenRouterClassifiesOffTopic()
    {
        var mockSearch = new Mock<ISearchService>();
        var mockEmbedding = new Mock<IEmbeddingService>();
        var mockAnswer = new Mock<IChatClient>();
        var mockTools = new Mock<IChatClient>();
        var mockVerifier = new Mock<IChatClient>();

        var agents = new HrAgentSet(
            Router: StubTextAgent("OFF_TOPIC"),
            Answer: mockAnswer.Object.AsAIAgent(instructions: RagOrchestrator.AgentInstructions),
            Verifier: mockVerifier.Object.AsAIAgent(),
            ToolsAgent: mockTools.Object.AsAIAgent());

        var orchestrator = new RagOrchestrator(
            mockSearch.Object,
            mockEmbedding.Object,
            agents,
            new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions())));

        var result = await orchestrator.AskAsync("Who won the World Cup?", "u1", "HR");

        result.Answer.Should().Be("I don't have that in the HR policy documents.");
        result.Sources.Should().BeEmpty();
        result.ConversationId.Should().BeNull();
        mockEmbedding.Verify(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        mockSearch.Verify(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        mockAnswer.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        mockTools.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        mockVerifier.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Ask_RoutesToToolsAgent_WhenRouterClassifiesEmployeeData()
    {
        var mockSearch = new Mock<ISearchService>();
        var mockEmbedding = new Mock<IEmbeddingService>();
        var mockAnswer = new Mock<IChatClient>();
        var mockTools = new Mock<IChatClient>();
        mockTools
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "You have 12 PTO days remaining.")));

        var agents = new HrAgentSet(
            Router: StubTextAgent("EMPLOYEE_DATA"),
            Answer: mockAnswer.Object.AsAIAgent(instructions: RagOrchestrator.AgentInstructions),
            Verifier: StubTextAgent("""{"verified":true}"""),
            ToolsAgent: mockTools.Object.AsAIAgent());

        var orchestrator = new RagOrchestrator(
            mockSearch.Object,
            mockEmbedding.Object,
            agents,
            new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions())));

        var result = await orchestrator.AskAsync("How many PTO days do I have?", "emp-42", "Engineering");

        result.Answer.Should().Be("You have 12 PTO days remaining.");
        result.Sources.Should().BeEmpty();
        result.ConversationId.Should().BeNull();
        mockTools.Verify(
            c => c.GetResponseAsync(
                It.Is<IEnumerable<ChatMessage>>(msgs => msgs.Any(m => m.Text != null && m.Text.Contains("Employee userId: emp-42"))),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        mockSearch.Verify(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        mockAnswer.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Ask_DowngradesToFallback_WhenVerifierRejectsAnswer()
    {
        var mockSearch = new Mock<ISearchService>();
        mockSearch
            .Setup(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SearchChunk("1", "PTO accrues at 1.25 days per month.", "pto-policy.docx", "Accrual") });

        var mockEmbedding = new Mock<IEmbeddingService>();
        mockEmbedding
            .Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.1f, 0.2f, 0.3f]);

        var mockAnswer = new Mock<IChatClient>();
        mockAnswer
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"answer":"Unsupported claim","usedChunkIndices":[0]}""")));

        var agents = new HrAgentSet(
            Router: StubTextAgent("POLICY"),
            Answer: mockAnswer.Object.AsAIAgent(instructions: RagOrchestrator.AgentInstructions),
            Verifier: StubTextAgent("""{"verified":false}"""),
            ToolsAgent: StubTextAgent("not used"));

        var orchestrator = new RagOrchestrator(
            mockSearch.Object,
            mockEmbedding.Object,
            agents,
            new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions())));

        var result = await orchestrator.AskAsync("What is our PTO policy?", "u1", "HR");

        result.Answer.Should().Be("I don't have that in the HR policy documents.");
        result.Sources.Should().BeEmpty();
        result.ConversationId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Ask_SkipsRouterAndPrefixesLastQuestion_OnConversationFollowUp()
    {
        var mockSearch = new Mock<ISearchService>();
        mockSearch
            .Setup(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SearchChunk("1", "PTO accrues at 1.25 days per month.", "pto-policy.docx", "Accrual") });

        var capturedSearchTexts = new List<string>();
        var mockEmbedding = new Mock<IEmbeddingService>();
        mockEmbedding
            .Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((text, _) => capturedSearchTexts.Add(text))
            .ReturnsAsync([0.1f, 0.2f, 0.3f]);

        var mockRouter = new Mock<IChatClient>();
        mockRouter
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "POLICY")));

        var mockAnswer = new Mock<IChatClient>();
        mockAnswer
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"answer":"Answer text","usedChunkIndices":[0]}""")));

        var agents = new HrAgentSet(
            Router: mockRouter.Object.AsAIAgent(),
            Answer: mockAnswer.Object.AsAIAgent(instructions: RagOrchestrator.AgentInstructions),
            Verifier: StubTextAgent("""{"verified":true}"""),
            ToolsAgent: StubTextAgent("not used"));

        var orchestrator = new RagOrchestrator(
            mockSearch.Object,
            mockEmbedding.Object,
            agents,
            new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions())));

        var firstResult = await orchestrator.AskAsync("What is our PTO policy?", "u1", "HR");
        var followUpResult = await orchestrator.AskAsync("What about managers?", "u1", "HR", firstResult.ConversationId);

        followUpResult.ConversationId.Should().Be(firstResult.ConversationId);
        mockRouter.Verify(
            c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Once); // called only on the first turn, skipped on the follow-up
        capturedSearchTexts.Should().Equal("What is our PTO policy?", "What is our PTO policy? What about managers?");
    }

    [Fact]
    public async Task Ask_PassesUserIdAndDepartmentInAdditionalProperties_ToUsageLoggingChatClient()
    {
        var mockSearch = new Mock<ISearchService>();
        mockSearch
            .Setup(s => s.SearchAsync(It.IsAny<float[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SearchChunk("1", "PTO accrues at 1.25 days per month.", "pto-policy.docx", "Accrual") });

        var mockEmbedding = new Mock<IEmbeddingService>();
        mockEmbedding
            .Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.1f, 0.2f, 0.3f]);

        ChatOptions? capturedOptions = null;
        var mockInnerAnswer = new Mock<IChatClient>();
        mockInnerAnswer
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((_, opts, _) => capturedOptions = opts)
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"answer":"Answer text","usedChunkIndices":[0]}""")));

        var mockLogger = new Mock<ILogger<UsageLoggingChatClient>>();
        var usageLoggingClient = new UsageLoggingChatClient(mockInnerAnswer.Object, mockLogger.Object);

        var agents = new HrAgentSet(
            Router: StubTextAgent("POLICY"),
            Answer: usageLoggingClient.AsAIAgent(instructions: RagOrchestrator.AgentInstructions),
            Verifier: StubTextAgent("""{"verified":true}"""),
            ToolsAgent: StubTextAgent("not used"));

        var orchestrator = new RagOrchestrator(
            mockSearch.Object,
            mockEmbedding.Object,
            agents,
            new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions())));

        await orchestrator.AskAsync("What is our PTO policy?", "user-123", "Finance");

        capturedOptions.Should().NotBeNull();
        capturedOptions!.AdditionalProperties.Should().ContainKey("userId").WhoseValue.Should().Be("user-123");
        capturedOptions.AdditionalProperties.Should().ContainKey("department").WhoseValue.Should().Be("Finance");
        mockLogger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("user-123") && v.ToString()!.Contains("Finance")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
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
