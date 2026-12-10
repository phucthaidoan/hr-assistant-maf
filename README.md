# HR Knowledge Assistant

A multi-agent HR policy assistant: an employee asks a question in plain English, a Router agent
decides whether it needs grounded document retrieval, an employee-specific tool call, or should
be rejected outright, and — for policy questions — a Verifier agent independently re-checks the
answer's citations before it reaches the caller. Built on **Microsoft Agent Framework (MAF)**,
Azure OpenAI, and Azure AI Search.

Actively developed portfolio project · .NET 10 / Angular 22 · MIT licensed · 7/7 tests passing ·
verified end-to-end on a live Azure deployment, resources since cleaned up per standard cloud
hygiene (see [Verified](#verified) and [Deployment](#deployment) to redeploy).

## See it

![Grounded answer with citation](output/02-grounded-answer-with-citation.png)

A PTO question, answered from the actual policy document with a clickable citation — not the
model's general knowledge. An off-topic or out-of-scope question gets the exact fallback string
instead (see [Verified](#verified) below for how that's proven, not just claimed).

## Architecture

```
"What's our PTO carryover policy?"
        │
        ▼
Angular chat UI ──POST /api/ask──▶ ASP.NET Core API (Microsoft Agent Framework)
                                          │
                                Router agent classifies the question
                                          │
                    ┌─────────────────────┼─────────────────────┐
                    ▼                     ▼                     ▼
               OFF_TOPIC             EMPLOYEE_DATA            POLICY
             fallback string,      ToolsAgent answers      embed + vector
             no further calls      via function calling    search (Azure AI
                                    (PTO balance, policy    Search) → Answer
                                    effective dates)         agent (grounded,
                                                              structured JSON)
                                                                     │
                                                              Verifier agent
                                                            re-checks citations
                                                                     │
                                                                     ▼
                          { answer, sources: [{ document, section }], conversationId }
```

The Router runs first so an off-topic question never reaches retrieval at all, and a question
about the requesting employee's own data doesn't get mishandled by a document-retrieval pipeline
that was never going to find it. Policy questions go through grounded RAG, then an independent
Verifier pass before the answer is returned. A `conversationId` on the policy branch resumes a
real MAF `AgentSession`, so a follow-up question carries full turn history.

## Business problem & key features

HR teams field the same handful of policy questions on repeat — PTO accrual, remote work rules,
dress code — and answering them well from a static document library has two failure modes: an
employee gives up and asks a person anyway, or a chatbot answers confidently from the model's
general training data instead of the company's actual, current policy, which is a real
compliance risk, not just an annoyance. This project's answer is to make grounding structural,
not a prompt-engineering hope:

- **Grounded retrieval, not generation.** The Answer agent's system prompt and JSON schema
  restrict it to the retrieved context; if nothing relevant is retrieved, the fallback is
  returned without the model being called at all — there's no path from "empty retrieval" to a
  free-generated answer.
- **A Router agent classifies before anything else runs.** Off-topic questions are rejected with
  a single classification call and nothing else. Employee-data questions ("what's my PTO
  balance") are recognized as a different kind of question entirely, before retrieval ever gets
  a chance to return irrelevant policy chunks for them.
- **A Verifier agent double-checks citations.** The Answer agent's structured output already
  scopes citations to chunks it says it used; the Verifier independently re-checks that the
  cited source text actually supports what the answer claims, and the orchestrator downgrades to
  the fallback if it doesn't hold up.
- **Tool calling for data the documents don't contain.** PTO balance and policy effective dates
  are answered via `AIFunctionFactory` function calls against mock employee data, not retrieval —
  the right tool for a question that isn't really about the policy documents at all.
- **Threaded conversations.** A `conversationId` resumes a real MAF `AgentSession`, so a
  follow-up like "what about the exception for managers?" is answered with the prior turn's
  context, not as an isolated, unanswerable fragment.
- **Builds and tests with zero cloud credentials.** Anyone can clone this, run `dotnet build` and
  `dotnet test`, and get a fully green result without ever touching an Azure subscription.

## Verified

| Capability | Result |
|---|---|
| Grounding fallback under empty retrieval | `Ask_ReturnsFallback_WhenNoRelevantChunksFound` — asserts the exact fallback string is returned and the Answer agent is **never** called |
| Transient Azure OpenAI failure (HTTP 429) | `Ask_RetriesThenSucceeds_OnSimulatedRateLimit` — 2 simulated failures then success, Polly retries exactly 3 times, citation still maps to the right source |
| Full solution build, zero Azure credentials configured | `dotnet build HrAssistant.slnx` succeeds with no `dotnet user-secrets` set anywhere |
| Test suite | `dotnet test HrAssistant.Api.Tests` → 7/7 passing |
| End-to-end grounding proof against real Azure resources | Verified directly against a live Azure OpenAI (`gpt-4o`) + Azure AI Search deployment — all four Router branches (grounded + cited, tool-calling, off-topic reject, out-of-scope fallback) exercised via real API calls, not mocks (see screenshot above and more in [`output/`](output)). |
| Public URL deployment (App Service + Static Web Apps) | Deployed and grounding-verified live via `curl` against the deployed API — real Router → Answer → Verifier round-trip, cited source document included. Resources torn down afterward per standard cloud hygiene (Azure OpenAI is pay-per-token, not idle-free) — see [Deployment](#deployment) to stand it back up. |

## Tech stack & project highlights

| Layer | Technology | Why |
|---|---|---|
| Agent orchestration | Microsoft Agent Framework (`Microsoft.Agents.AI` + `Microsoft.Agents.AI.Workflows` 1.17) | `WorkflowBuilder` (`AddSwitch`, conditional `AddEdge` gates, `InProcessExecution.RunAsync`) wires `ChatClientAgent`, `AgentSession`, and `AIFunctionFactory` across the Router/Answer/Verifier/ToolsAgent graph |
| Chat + embeddings | Azure OpenAI (`gpt-4o`, `text-embedding-3-small`) | Structured JSON-schema output for the Answer/Verifier agents; one resource backs both chat and embeddings |
| Vector search | Azure AI Search (HNSW, cosine similarity) | Managed vector index with a Free/F1 tier that's genuinely free for a demo-scale corpus |
| API | ASP.NET Core 10 | Minimal-hosting Web API, single `POST /api/ask` endpoint, DI-friendly agent wiring |
| Resilience | Polly | Exponential-backoff retry scoped to the Answer agent's call, not a blanket wrapper, so it doesn't mask real failures elsewhere |
| Frontend | Angular 22 (standalone components, signals) | Small enough surface area that a signals-based single component is the right amount of framework, not too little or too much |
| Document processing | `UglyToad.PdfPig`, `DocumentFormat.OpenXml`, `Microsoft.ML.Tokenizers` | Real token-based chunking (cl100k_base) rather than a word-count approximation, against real PDF/DOCX parsers rather than plain-text stand-ins |
| Testing | xUnit + Moq + FluentAssertions | Tests mock at the `IChatClient` boundary and drive the actual production code path (`agent.RunAsync`), not a parallel test-only path |

A few implementation choices worth calling out beyond the table:

- **The retry policy wraps `agent.RunAsync` specifically**, not the raw HTTP call, so
  `UsageLoggingChatClient` (a `DelegatingChatClient` logging token usage + `userId`/`department`)
  still fires on every attempt, retried or not — the telemetry guarantee holds even when the
  network doesn't cooperate on the first try.
- **Structured citations reflect what the model actually used**, not everything vector search
  retrieved. `usedChunkIndices` is bounds-checked against the real retrieved set before being
  trusted, since a model can hallucinate an index outside that range.
- **A follow-up question's retrieval embedding is prefixed with the prior question**, since the
  raw follow-up alone ("what about the exception for managers?") tends to retrieve poor chunks on
  its own — the Answer agent itself sees full turn history via the resumed session regardless.
- **Citations are clickable.** The API serves the ingested source documents directly at
  `GET /source-docs/<filename>`, so the UI can link each citation straight back to the original
  file rather than just naming it.

## Quick start

**Prerequisites:** .NET 10 SDK · Node.js 20.19+ / npm · an Azure OpenAI resource with a chat
deployment (e.g. `gpt-4o`) and an embedding deployment (e.g. `text-embedding-3-small`) · an
Azure AI Search resource (Free/F1 tier is enough for a demo).

Configure credentials via [user secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets)
(already initialized in both `.csproj` files, so nothing sensitive lands in source control):

```powershell
cd HrAssistant.Api
dotnet user-secrets set "AzureOpenAI:Endpoint" "https://<your-resource>.openai.azure.com/"
dotnet user-secrets set "AzureOpenAI:ApiKey" "<your-key>"
dotnet user-secrets set "AzureOpenAI:ChatDeployment" "gpt-4o"
dotnet user-secrets set "AzureOpenAI:EmbeddingDeployment" "text-embedding-3-small"
dotnet user-secrets set "AzureSearch:Endpoint" "https://<your-search-resource>.search.windows.net/"
dotnet user-secrets set "AzureSearch:ApiKey" "<your-search-admin-key>"
dotnet user-secrets set "AzureSearch:IndexName" "hr-policies"

cd ../HrAssistant.Ingestion
dotnet user-secrets set "AzureOpenAI:Endpoint" "https://<your-resource>.openai.azure.com/"
dotnet user-secrets set "AzureOpenAI:ApiKey" "<your-key>"
dotnet user-secrets set "AzureOpenAI:EmbeddingDeployment" "text-embedding-3-small"
dotnet user-secrets set "AzureSearch:Endpoint" "https://<your-search-resource>.search.windows.net/"
dotnet user-secrets set "AzureSearch:ApiKey" "<your-search-admin-key>"
dotnet user-secrets set "AzureSearch:IndexName" "hr-policies"
```

Without these set, both apps still **build and run** — Api starts fine, Ingestion prints a clear
error and exits — `dotnet build`/`dotnet test` never require live Azure resources. If you use a
different embedding model, update `EmbeddingDimensions` in
[`HrAssistant.Ingestion/Program.cs`](HrAssistant.Ingestion/Program.cs) to match its vector size
(1536 for `text-embedding-3-small`/`text-embedding-ada-002`, 3072 for `text-embedding-3-large`).

Index the sample HR policies, then run the API and the UI:

```powershell
cd HrAssistant.Ingestion && dotnet run -- ../docs/sample-hr-policies
cd ../HrAssistant.Api && dotnet run     # https://localhost:7114
cd ../hr-assistant-ui && npm start      # http://localhost:4200
```

Re-running ingestion is safe — chunk IDs are content-hashed, so it updates in place rather than
duplicating; pass `--recreate-index` to drop and rebuild from scratch. Try the API directly with
the included [`HrAssistant.Api.http`](HrAssistant.Api/HrAssistant.Api.http) file, curl, or
Postman:

```json
POST https://localhost:7114/api/ask
{ "question": "How much PTO do I accrue per month?", "userId": "demo-user", "department": "HR" }
```

The response includes a `conversationId` on policy questions — pass it back in a follow-up
request to continue that thread. Then try the three other paths through the Router: an
out-of-scope policy question (*"What is the dress code on Mars?"*) for the exact grounding
fallback, something off-topic entirely (*"What's the weather like today?"*) for an immediate
`OFF_TOPIC` rejection, and *"What's my PTO balance?"* for the `EMPLOYEE_DATA` tool-calling path.

```powershell
dotnet test HrAssistant.Api.Tests
```

## Project structure

| Project | What it is |
|---|---|
| [`HrAssistant.Api`](HrAssistant.Api) | ASP.NET Core 10 Web API. Single endpoint `POST /api/ask`. Router agent classifies each question, then either short-circuits to the grounding fallback, answers via the tool-calling agent, or runs the grounded RAG pipeline followed by the Verifier agent. |
| [`HrAssistant.Ingestion`](HrAssistant.Ingestion) | One-off console app. Reads PDF/DOCX files from a folder, extracts text, chunks it (~300 tokens, ~50-token overlap, real tokenizer), embeds each chunk, and upserts it into the `hr-policies` Azure AI Search index. |
| [`HrAssistant.Api.Tests`](HrAssistant.Api.Tests) | xUnit + Moq + FluentAssertions. Two tests: grounding fallback when nothing relevant is retrieved, and Polly retry-then-succeed on a simulated Azure OpenAI 429. |
| [`hr-assistant-ui`](hr-assistant-ui) | Angular 22 standalone chat UI. One component: message list, "Sources" list per answer, loading state. |
| [`docs/sample-hr-policies`](docs/sample-hr-policies) | 3 generated sample HR policy documents (2 DOCX, 1 PDF) so ingestion has something to index immediately. |

## Documentation

| Doc | What's in it |
|---|---|
| [`deployment/azure/`](deployment/azure) | `provision.sh` / `deploy.sh` / `teardown.sh` — idempotent scripts for standing up and tearing down the Azure OpenAI + Azure AI Search + App Service + Static Web Apps resources this app needs. |
| [`deployment/local/cleanup.md`](deployment/local/cleanup.md) | Copy-pasteable commands for reclaiming local build/dependency disk space. |

## Known limitations & roadmap

Stated plainly rather than left implicit:

- **No authentication or rate limiting.** `userId`/`department` are client-supplied, not
  verified against any identity system — fine for a demo, not for anything handling real
  employee data.
- **In-memory conversation store.** `InMemoryConversationStore` doesn't survive a restart and
  isn't multi-instance-safe; a real deployment would need Redis or Cosmos DB instead.
- **Retry coverage is partial by design.** Only the Answer agent's call is wrapped in the Polly
  retry policy; Router, Verifier, and ToolsAgent calls are unretried in this round.
- **No CI pipeline.** Tests run locally (`dotnet test`) — there's no `.github/workflows` running
  them on push yet.
- **Mock employee data.** PTO balances and policy effective dates come from an in-memory
  dictionary in `HrToolsCatalog`, not a real HR system.
- **Deployed to production.** API on Azure App Service, UI on Azure Static Web Apps, both
  grounding-verified live end-to-end (see [Verified](#verified)); resources are cleaned up
  between verification passes per standard cloud hygiene — `deployment/azure/deploy.sh` stands
  it back up on demand, see [Deployment](#deployment) below.

Roadmap, in rough priority order: add a GitHub Actions CI workflow running `dotnet test` on
every push; add basic API-key auth before treating this as anything beyond a portfolio demo;
longer-term: audio/image/video/URL input. (The orchestration layer now runs on a
`Microsoft.Agents.AI.Workflows` `WorkflowBuilder` graph, and all Router/Verifier/ToolsAgent/telemetry
branches are covered by unit tests.)

## Deployment

`deployment/azure/deploy.sh` deploys `HrAssistant.Api` to Azure App Service (Linux,
`DOTNETCORE|10.0` native runtime, F1/Free tier by default) and `hr-assistant-ui` to Azure Static
Web Apps (Free tier), in the same resource group `provision.sh` created — so `teardown.sh` still
deletes everything with one command. It wires them together automatically: the Angular
production build gets the real deployed API URL baked in via `angular.json`'s
`fileReplacements`, and the API's CORS is updated to allow the deployed Static Web App's origin.

```powershell
deployment/azure/deploy.sh
```

Prerequisites: `deployment/local/.env` (from `provision.sh`), the .NET SDK, and node/npx. Static
Web Apps is only available in 5 regions — `swedencentral`, where `provision.sh` puts everything
else, isn't one of them, so the Static Web App defaults to `eastus2` (override via
`SWA_LOCATION` if that region is closed to new customers on your subscription — this happened
with `westeurope` while building this).

The script prints both deployed URLs when done. Give the API ~30-60s after first deploy (F1 tier
cold start) before re-running the same grounding proof as local dev. F1 (Free) App Service has
real limitations worth knowing for anything beyond a demo: no "Always On" (the app can cold-start
after idling) and a ~60 CPU-minute/day quota — bump `PLAN_SKU` (e.g. `B1`) if that matters.

## License

[MIT](LICENSE)
