# Design

## Context

See `proposal.md` for motivation and scope.

In the current codebase:
- `Program.cs` registers `HrAgentSet` (`Router`, `Answer`, `Verifier`, `ToolsAgent`) as a singleton built from a `UsageLoggingChatClient`-wrapped `IChatClient`, and registers `IRagOrchestrator` -> `RagOrchestrator` as a singleton.
- `UsageLoggingChatClient` inspects `ChatOptions.AdditionalProperties` (`userId`, `department`) on every `GetResponseAsync` call so Application Insights traces capture per-user token usage.
- `RagOrchestrator` applies Polly's 3-retry exponential backoff (`_retryPolicy`) exclusively to `_agents.Answer.RunAsync(...)`, enforces `ChatResponseFormat.ForJsonSchema(...)` on both `Answer` and `Verifier`, bounds-checks `usedChunkIndices` against retrieved `SearchChunk`s, and serializes/deserializes `Answer`'s `AgentSession` (plus `LastQuestion`) in `IConversationStore` on the `POLICY` branch only.
- `HrAssistant.Api.Tests/RagOrchestratorTests.cs` constructs `RagOrchestrator` with mocked `ISearchService`, `IEmbeddingService`, and `IChatClient` instances wrapped via `.AsAIAgent(...)`.

## Goals / Non-Goals

**Goals:**
- Express the entire branching and gating control flow inside `RagOrchestrator` using `Microsoft.Agents.AI.Workflows` (`1.17.0`): `WorkflowBuilder`, `AddSwitch`, conditional `AddEdge` predicates, `BindAsExecutor`, custom `Executor<TIn, TOut>` nodes, and `InProcessExecution.RunAsync`.
- Keep all `Executor` nodes stateless across requests so a single compiled `Workflow` instance (or per-`RagOrchestrator` instance) is thread-safe under concurrent `POST /api/ask` requests.
- Keep `IRagOrchestrator` and `RagOrchestrator` constructor dependencies unchanged so `Program.cs` and existing unit tests require no structural API changes.

**Non-Goals:**
- Replacing `WorkflowBuilder` with `AgentWorkflowBuilder` high-level presets (`BuildSequential`, `BuildConcurrent`, `CreateHandoffBuilderWith`, `CreateGroupChatBuilderWith`), which pass conversational `ChatMessage` streams rather than deterministic retrieval gates and JSON-schema DTOs.
- Adding SSE/SignalR streaming (`RunStreamingAsync`) or modifying `AskController`, `AskModels`, or `hr-assistant-ui/`.
- Replacing `IConversationStore` (`AgentSession` persistence across HTTP requests) with MAF workflow run checkpointing.

## Decisions

### 1. `WorkflowBuilder` graph instead of `AgentWorkflowBuilder` presets
- **Choice**: Use `WorkflowBuilder` with explicit edges and `AddSwitch` rather than `AgentWorkflowBuilder.BuildSequential` or `CreateHandoffBuilderWith`.
- **Rationale**: The `POLICY` pipeline relies on non-agent gates between LLM calls—prefixing `LastQuestion`, checking `chunks.Count == 0`, parsing `GroundedAnswerResponse`, bounds-checking `usedChunkIndices`, and skipping `Verifier` when `Answer` returns `GroundingFallbackMessage`. `CreateHandoffBuilderWith` also introduces tool-calling handoffs that weaken the strict tool-free isolation on `Answer` and `Router`.
- **Alternative**: Wrapping only `Answer -> Verifier` in `BuildSequential`, which would still lose deterministic JSON citation validation and fallback short-circuiting between those two agents.

### 2. Custom `Executor` / `BindAsExecutor` wrappers around `ChatClientAgent.RunAsync`
- **Choice**: Wrap `Answer`, `Verifier`, `Router`, and `ToolsAgent` invocations in `BindAsExecutor` / `Executor<TIn, TOut>` nodes that invoke `agent.RunAsync(...)` rather than binding raw `ChatClientAgent` instances directly to graph edges.
- **Rationale**: Raw `AIAgent` edge binding does not natively inject per-request `AdditionalProperties` (`userId`, `department`), per-node `ChatResponseFormat.ForJsonSchema(...)`, `Answer`-scoped Polly retry, or `Answer`-scoped `AgentSession` deserialization. Keeping `agent.RunAsync(...)` inside thin executor handlers preserves `UsageLoggingChatClient` logging and exact retry semantics.
- **Alternative**: Moving retry and telemetry enrichment into `DelegatingChatClient` middleware; rejected because it would apply Polly retries to `Router`/`Verifier`/`ToolsAgent` (violating current scoped retry behavior) and complicate per-request `AdditionalProperties` flow.

### 3. Immutable carrier DTOs across graph edges
- **Choice**: Pass immutable internal records (`AskInput` -> `RoutedAsk` -> `RetrievedContext` -> `AnswerDraft`) along workflow edges so downstream nodes (`Verifier`, `SaveSession`) receive `Question`, `UserId`, `Department`, `ConversationId`, `Chunks`, and `AgentSession` without shared mutable fields.
- **Rationale**: `RagOrchestrator` is a DI singleton, so workflow execution must remain isolated per request. Immutable message envelopes make concurrent `InProcessExecution.RunAsync` calls safe.
- **Alternative**: Storing per-request state in scoped `IWorkflowContext` shared state keys; carrier DTOs give compile-time type safety on `AddEdge<T>` and `AddSwitch` predicates.

### 4. Compiled `Workflow` topology
The workflow graph built in `RagOrchestrator` follows this topology:

```text
[Router] (skips Router LLM if ExistingConversation != null -> "POLICY")
   |-- Branch == "OFF_TOPIC"     --> [OffTopicFallback] ----------> Output(AskResult)
   |-- Branch == "EMPLOYEE_DATA" --> [ToolsAgent] ----------------> Output(AskResult)
   +-- Default ("POLICY")        --> [RetrieveChunks]
                                        |-- Chunks.Count == 0 ----> [EmptyChunksFallback] --> Output(AskResult)
                                        +-- Chunks.Count > 0  ----> [Answer]
                                                                       |-- Answer == fallback --> [SaveSession] --> Output(AskResult)
                                                                       +-- Answer != fallback --> [Verifier] -----> [SaveSession] --> Output(AskResult)
```

`AskAsync` checks `_conversationStore.Get(conversationId)` first, constructs `AskInput`, executes `await using Run run = await InProcessExecution.RunAsync(_workflow, input, cancellationToken)`, and extracts the final `AskResult` from `run.NewEvents.OfType<WorkflowOutputEvent>()`.

## Risks / Trade-offs

- **[Exact `Microsoft.Agents.AI.Workflows` 1.17.0 API variance]** → Signatures for `AddSwitch`, `BindAsExecutor`, `WorkflowOutputEvent`, or `InProcessExecution.RunAsync` may differ slightly in `1.17.0` (e.g., `AddEdge` generic constraints or `IWorkflowContext` parameters). Mitigation: inspect the restored `1.17.0` assembly metadata immediately after adding the NuGet reference and adjust executor/edge syntax before refactoring logic.
- **[Workflow runtime exception / cancellation propagation]** → `InProcessExecution.RunAsync` may wrap executor exceptions or handle `CancellationToken` differently from direct `await` calls. Mitigation: test exception/retry propagation explicitly with `Ask_RetriesThenSucceeds_OnSimulatedRateLimit` and inspect `run.NewEvents` for error events if an unhandled exception occurs.
- **[Added boilerplate vs. imperative C#]** → Graph DTOs and executor wrappers increase line count relative to the current 302-line `RagOrchestrator.cs`. Mitigation: keep internal workflow records and executor helpers concise and co-located inside `HrAssistant.Api/Services/` so the public API and DI graph remain minimal.
