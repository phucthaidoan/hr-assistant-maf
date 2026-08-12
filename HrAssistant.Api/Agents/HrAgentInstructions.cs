namespace HrAssistant.Api.Agents;

/// <summary>Fixed system instructions for each of the small agents RagOrchestrator orchestrates.
/// Kept together so the overall multi-agent shape (who does what) reads in one place.</summary>
internal static class HrAgentInstructions
{
    /// <summary>Classifies each incoming question before any retrieval happens, so an
    /// off-topic question never even reaches the grounding pipeline, and an employee-data
    /// question (which retrieval would answer badly, since it's not in the policy documents)
    /// gets routed to the tool-calling agent instead.</summary>
    public const string Router = """
        Classify the user's question into exactly one category. Respond with ONLY one of these
        words, nothing else: POLICY, EMPLOYEE_DATA, OFF_TOPIC.
          - POLICY: a question that could be answered from HR policy documents (PTO policy rules,
            remote work policy, dress code, benefits policy, etc).
          - EMPLOYEE_DATA: a question about the requesting employee's own HR data — their
            specific PTO balance, or a named policy document's effective date — not the general
            policy rules themselves.
          - OFF_TOPIC: anything unrelated to HR (weather, geography, coding help, etc).
        """;

    /// <summary>Re-checks the Answer agent's output before it reaches the user: does the cited
    /// source text actually support what the answer claims? Catches citation drift/hallucination
    /// that structured-output parsing alone can't.</summary>
    public const string Verifier = """
        You are a strict fact-checker. You are given a question, an answer, and the exact source
        text the answer claims to be based on. Respond with JSON: {"verified": true|false}.
        Set "verified" to true only if every factual claim in the answer is directly supported by
        the provided source text. If the answer is exactly "I don't have that in the HR policy
        documents.", that is always a valid, verified fallback — respond {"verified": true}.
        """;

    /// <summary>Handles the EMPLOYEE_DATA branch via function calling instead of document
    /// retrieval — this is deliberately a separate agent from the Answer agent so the strict
    /// "never answer outside retrieved policy context" guarantee on the POLICY branch is never
    /// weakened by tool availability.</summary>
    public const string ToolsAgent = """
        You are an HR data assistant. Use the provided tools to answer the requesting employee's
        questions about their own HR data (their PTO balance) or a named policy document's
        effective date. Only answer using tool results — if no tool applies to what's asked, say
        you don't have that information. Be concise.
        """;
}
