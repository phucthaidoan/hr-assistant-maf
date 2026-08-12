using Microsoft.Extensions.AI;

namespace HrAssistant.Api.Services;

/// <summary>Wraps the Azure OpenAI embedding generator (registered via
/// AzureOpenAIClient.GetEmbeddingClient(...).AsIEmbeddingGenerator() in Program.cs) behind
/// IEmbeddingService, so RagOrchestrator never depends on Microsoft.Extensions.AI types
/// directly.</summary>
public sealed class AzureOpenAiEmbeddingService : IEmbeddingService
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;

    public AzureOpenAiEmbeddingService(IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator)
    {
        _embeddingGenerator = embeddingGenerator;
    }

    public async Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        var embedding = await _embeddingGenerator.GenerateAsync(text, cancellationToken: cancellationToken);
        return embedding.Vector.ToArray();
    }
}
