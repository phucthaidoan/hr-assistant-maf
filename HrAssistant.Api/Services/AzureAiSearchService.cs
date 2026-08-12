using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;

namespace HrAssistant.Api.Services;

/// <summary>Queries the "hr-policies" Azure AI Search vector index for the chunks nearest to a
/// question embedding. Mirrors the index schema written by HrAssistant.Ingestion.</summary>
public sealed class AzureAiSearchService : ISearchService
{
    private const string VectorFieldName = "embedding";
    private readonly SearchClient _searchClient;
    private readonly ILogger<AzureAiSearchService> _logger;

    public AzureAiSearchService(SearchClient searchClient, ILogger<AzureAiSearchService> logger)
    {
        _searchClient = searchClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SearchChunk>> SearchAsync(float[] questionEmbedding, int topK, CancellationToken cancellationToken = default)
    {
        var searchOptions = new SearchOptions
        {
            Size = topK,
            Select = { "id", "content", "sourceDocument", "sourceSection" },
            VectorSearch = new()
            {
                Queries = { new VectorizedQuery(questionEmbedding) { KNearestNeighborsCount = topK, Fields = { VectorFieldName } } }
            }
        };

        Response<SearchResults<SearchDocument>> response =
            await _searchClient.SearchAsync<SearchDocument>(searchText: null, searchOptions, cancellationToken);

        var chunks = new List<SearchChunk>();
        await foreach (SearchResult<SearchDocument> result in response.Value.GetResultsAsync())
        {
            var doc = result.Document;
            chunks.Add(new SearchChunk(
                Id: doc.GetString("id"),
                Content: doc.GetString("content"),
                SourceDocument: doc.GetString("sourceDocument"),
                SourceSection: doc.GetString("sourceSection")));
        }

        _logger.LogInformation("Vector search returned {ChunkCount} chunks (topK={TopK})", chunks.Count, topK);
        return chunks;
    }
}
