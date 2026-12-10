# Tasks

## 1. Workflow Dependency Setup

- [x] 1.1 Add `Microsoft.Agents.AI.Workflows` (`1.17.0`) package reference to `HrAssistant.Api/HrAssistant.Api.csproj` and run `dotnet restore HrAssistant.slnx` to verify it resolves cleanly alongside `Microsoft.Agents.AI` (`1.17.0`) without conflicts.
- [x] 1.2 Inspect the restored `Microsoft.Agents.AI.Workflows` `1.17.0` assembly APIs (`WorkflowBuilder`, `AddSwitch`, `AddEdge`, `BindAsExecutor`, `Executor<TIn, TOut>`, `InProcessExecution.RunAsync`, `WorkflowOutputEvent`) and confirm exact signatures match the `design.md` topology.

## 2. Workflow Graph & Executor Implementation

- [x] 2.1 Define the immutable workflow carrier records (`AskInput`, `RoutedAsk`, `RetrievedContext`, `AnswerDraft`) and implement the `Router`, `OffTopicFallback`, `ToolsAgent`, `RetrieveChunks`, and `EmptyChunksFallback` executors in `HrAssistant.Api/Services/RagOrchestrator.cs` (preserving `ConversationStore` lookup to bypass `Router` on existing `POLICY` threads and `LastQuestion` embedding prefixing); verify compilation with `dotnet build HrAssistant.Api/HrAssistant.Api.csproj`.
- [x] 2.2 Implement the `Answer`, `Verifier`, and `SaveSession` executors preserving `Answer`-scoped Polly `_retryPolicy`, `ChatOptions.ResponseFormat` JSON schemas, `AdditionalProperties` (`userId`, `department`) for `UsageLoggingChatClient`, bounds-checked `usedChunkIndices`, fail-open verification, and `AgentSession` serialization; verify compilation with `dotnet build HrAssistant.Api/HrAssistant.Api.csproj`.
- [x] 2.3 Wire the compiled `WorkflowBuilder` graph (`AddSwitch` + conditional `AddEdge` gates + `WithOutputFrom`) inside `RagOrchestrator`, replace the imperative flow in `AskAsync` with `InProcessExecution.RunAsync` + `WorkflowOutputEvent` extraction, and run `dotnet test HrAssistant.Api.Tests` to verify the existing tests (`Ask_ReturnsFallback_WhenNoRelevantChunksFound`, `Ask_RetriesThenSucceeds_OnSimulatedRateLimit`) pass.

## 3. Branch & Invariant Unit Test Coverage

- [x] 3.1 Add unit tests in `HrAssistant.Api.Tests/RagOrchestratorTests.cs` covering `OFF_TOPIC` short-circuiting, `EMPLOYEE_DATA` routing to `ToolsAgent`, `Verifier` rejection downgrading to fallback, and `ConversationId` follow-up skipping `Router` while prefixing `LastQuestion`; verify all tests pass via `dotnet test HrAssistant.Api.Tests` with zero Azure credentials.
- [x] 3.2 Add a unit test in `HrAssistant.Api.Tests/RagOrchestratorTests.cs` asserting `UsageLoggingChatClient` receives `userId` and `department` in `ChatOptions.AdditionalProperties` on `Answer` runs through the workflow executor; verify it passes via `dotnet test HrAssistant.Api.Tests`.

## 4. Solution Verification & Docs

- [x] 4.1 Update `README.md` architecture/tech-stack notes (and `HrAgentSet`/`RagOrchestrator` XML doc comments) to accurately describe the `Microsoft.Agents.AI.Workflows` `WorkflowBuilder` graph; verify links and markdown formatting.
- [x] 4.2 Run full solution build and test verification (`dotnet build HrAssistant.slnx` and `dotnet test HrAssistant.Api.Tests`) with no Azure user-secrets configured and confirm all builds and tests pass cleanly.
