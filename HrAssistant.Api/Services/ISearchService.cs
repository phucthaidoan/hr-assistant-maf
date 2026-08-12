namespace HrAssistant.Api.Services;

/// <summary>Vector search over the "hr-policies" Azure AI Search index. Kept as a thin interface so
/// RagOrchestrator can be unit tested without a live Azure AI Search resource.</summary>
public interface ISearchService
{
    Task<IReadOnlyList<SearchChunk>> SearchAsync(float[] questionEmbedding, int topK, CancellationToken cancellationToken = default);
}
