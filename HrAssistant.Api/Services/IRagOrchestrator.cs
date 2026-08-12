using HrAssistant.Api.Models;

namespace HrAssistant.Api.Services;

public interface IRagOrchestrator
{
    Task<AskResult> AskAsync(
        string question,
        string userId,
        string department,
        string? conversationId = null,
        CancellationToken cancellationToken = default);
}
