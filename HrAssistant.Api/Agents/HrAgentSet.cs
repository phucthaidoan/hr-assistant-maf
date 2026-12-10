using Microsoft.Agents.AI;

namespace HrAssistant.Api.Agents;

/// <summary>The small set of MAF ChatClientAgents RagOrchestrator orchestrates via a
/// Microsoft.Agents.AI.Workflows WorkflowBuilder graph (Router → Answer + Verifier, or
/// Router → ToolsAgent): a Router that classifies each question, the grounded Answer agent,
/// a Verifier that double-checks the Answer agent's citations, and a ToolsAgent for
/// employee-specific lookups via function calling. All built once in Program.cs from the
/// same logged IChatClient, registered as a single DI singleton.</summary>
public sealed record HrAgentSet(
    ChatClientAgent Router,
    ChatClientAgent Answer,
    ChatClientAgent Verifier,
    ChatClientAgent ToolsAgent);
