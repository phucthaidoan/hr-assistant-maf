using Microsoft.Extensions.AI;

namespace HrAssistant.Api.Services;

/// <summary>A DelegatingChatClient inserted into the ChatClientBuilder pipeline (before
/// .AsAIAgent(...) is called in Program.cs) so it fires around every chat call the agent makes.
/// Logs token usage plus the requesting user/department as structured ILogger properties, so
/// they land in Application Insights `traces` as filterable custom dimensions.</summary>
public sealed class UsageLoggingChatClient : DelegatingChatClient
{
    private readonly ILogger<UsageLoggingChatClient> _logger;

    public UsageLoggingChatClient(IChatClient innerClient, ILogger<UsageLoggingChatClient> logger)
        : base(innerClient)
    {
        _logger = logger;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);

        object? userId = null;
        object? department = null;
        options?.AdditionalProperties?.TryGetValue("userId", out userId);
        options?.AdditionalProperties?.TryGetValue("department", out department);

        _logger.LogInformation(
            "MAF chat call completed. UserId={UserId} Department={Department} Usage={@Usage}",
            userId,
            department,
            response.Usage);

        return response;
    }
}
