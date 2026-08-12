using Microsoft.Extensions.AI;

namespace HrAssistant.Api.Agents;

/// <summary>Mock/stub HR data lookups exposed to the ToolsAgent via AIFunctionFactory —
/// demonstrates MAF function calling for the EMPLOYEE_DATA branch (things that live in an HR
/// system, not in the policy documents Azure AI Search indexes). In-memory, demo-scale only; a
/// real deployment would call an actual HR system here instead.</summary>
internal static class HrToolsCatalog
{
    private static readonly Dictionary<string, double> PtoBalances = new(StringComparer.OrdinalIgnoreCase)
    {
        ["demo-user"] = 12.5,
    };

    private static readonly Dictionary<string, string> PolicyEffectiveDates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["paid-time-off-policy.docx"] = "2025-01-01",
        ["remote-work-policy.docx"] = "2024-06-15",
        ["dress-code-policy.pdf"] = "2023-09-01",
    };

    /// <summary>Gets the remaining PTO balance, in days, for the given employee userId.</summary>
    private static double GetPtoBalance(string userId) =>
        PtoBalances.TryGetValue(userId, out var balance) ? balance : 0;

    /// <summary>Gets the effective date of a named HR policy document, e.g.
    /// "paid-time-off-policy.docx".</summary>
    private static string GetPolicyEffectiveDate(string policyDocument) =>
        PolicyEffectiveDates.TryGetValue(policyDocument, out var date) ? date : "unknown";

    public static IList<AITool> BuildTools() =>
    [
        AIFunctionFactory.Create(
            GetPtoBalance,
            name: "get_pto_balance",
            description: "Gets the remaining PTO balance, in days, for the given employee userId."),
        AIFunctionFactory.Create(
            GetPolicyEffectiveDate,
            name: "get_policy_effective_date",
            description: "Gets the effective date of a named HR policy document, e.g. 'paid-time-off-policy.docx'."),
    ];
}
