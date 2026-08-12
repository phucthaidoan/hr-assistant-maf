namespace HrAssistant.Api.Services;

/// <summary>Generates an embedding vector for a piece of text via the Azure OpenAI embedding
/// deployment. Kept as a thin interface so RagOrchestrator can be unit tested without a live
/// Azure OpenAI resource.</summary>
public interface IEmbeddingService
{
    Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default);
}
