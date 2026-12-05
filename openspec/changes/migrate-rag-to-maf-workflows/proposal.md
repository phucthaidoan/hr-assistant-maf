# Proposal

## Why

The repository currently uses `Microsoft.Agents.AI` (`ChatClientAgent`, `AgentSession`, `AIFunctionFactory`) with manual C# branching inside `RagOrchestrator` rather than Microsoft Agent Framework's built-in orchestration engine. Migrating the orchestration layer to `Microsoft.Agents.AI.Workflows` (`WorkflowBuilder`) aligns the codebase with MAF's native graph-orchestration primitives and lets us observe how much of the hybrid RAG pipeline MAF's built-in workflow builder can express cleanly.

## What Changes

- Add `Microsoft.Agents.AI.Workflows` (`1.17.0`) to `HrAssistant.Api/HrAssistant.Api.csproj` to match the existing `Microsoft.Agents.AI` (`1.17.0`) packages.
- Refactor `RagOrchestrator` internals to construct and execute a typed `WorkflowBuilder` graph (`AddSwitch`, conditional `AddEdge` gates, `BindAsExecutor`, custom `Executor<TIn, TOut>` wrappers, and `InProcessExecution.RunAsync`) instead of manual imperative branching.
- Preserve all externally observable behavior and invariants:
  - `POST /api/ask` contract (`AskRequest` and `AskResult`) and `IRagOrchestrator` signature.
  - `Router` branching (`OFF_TOPIC`, `EMPLOYEE_DATA`, `POLICY`) and `Router` bypass when resuming an existing `POLICY` `ConversationId`.
  - Empty-retrieval grounding fallback gate (never calling `Answer` when zero chunks are retrieved).
  - `Answer` agent's scoped Polly 3-retry policy, JSON-schema structured output, bounds-checked `usedChunkIndices`, and `AdditionalProperties` (`userId`, `department`) for `UsageLoggingChatClient`.
  - `Verifier` agent's fail-open JSON verification and fallback downgrade on rejection.
  - `InMemoryConversationStore` `AgentSession` serialization/deserialization on the `POLICY` branch.
- Keep `HrAssistant.Api.Tests` green using the existing `ISearchService`, `IEmbeddingService`, and `IChatClient` mocks without requiring live Azure credentials.

## Capabilities

### New Capabilities
<!-- None: pure internal orchestration refactor preserving all existing observable behavior (`skip_specs: true` in `.openspec.yaml`). -->

### Modified Capabilities
<!-- None. -->

## Impact

- **Dependencies**: Adds `Microsoft.Agents.AI.Workflows` `1.17.0` to `HrAssistant.Api/HrAssistant.Api.csproj`.
- **Backend Code**: `HrAssistant.Api/Services/RagOrchestrator.cs` (plus optional internal workflow message/executor types alongside it in `HrAssistant.Api/Services/`).
- **Tests**: `HrAssistant.Api.Tests/RagOrchestratorTests.cs` (existing 2 tests continue passing; optional additional unit tests for `OFF_TOPIC`, `EMPLOYEE_DATA`, `Verifier` rejection, and `ConversationId` follow-up paths).
- **Unchanged**: `AskController`, `AskModels`, `Program.cs` DI registration (`IRagOrchestrator`), `UsageLoggingChatClient`, `HrToolsCatalog`, `HrAssistant.Ingestion`, `deployment/`, and `hr-assistant-ui/`.
