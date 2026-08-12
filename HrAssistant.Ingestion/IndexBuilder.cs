using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using HrAssistant.Ingestion.Chunking;

namespace HrAssistant.Ingestion;

/// <summary>Creates the "hr-policies" Azure AI Search vector index (if missing) and upserts
/// chunk documents into it. Schema: id, content, embedding, sourceDocument, sourceSection —
/// matches what HrAssistant.Api's AzureAiSearchService queries at runtime.</summary>
public sealed class IndexBuilder
{
    private const string VectorSearchProfileName = "hr-policies-vector-profile";
    private const string VectorSearchAlgorithmName = "hr-policies-hnsw";

    private readonly SearchIndexClient _indexClient;
    private readonly string _indexName;
    private readonly int _embeddingDimensions;

    public IndexBuilder(Uri searchEndpoint, AzureKeyCredential credential, string indexName, int embeddingDimensions)
    {
        _indexClient = new SearchIndexClient(searchEndpoint, credential);
        _indexName = indexName;
        _embeddingDimensions = embeddingDimensions;
    }

    public async Task DeleteIndexIfExistsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _indexClient.DeleteIndexAsync(_indexName, cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Nothing to delete.
        }
    }

    public async Task EnsureIndexExistsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _indexClient.GetIndexAsync(_indexName, cancellationToken);
            Console.WriteLine($"Index '{_indexName}' already exists; reusing it.");
            return;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Falls through to create it below.
        }

        var index = new SearchIndex(_indexName)
        {
            Fields =
            {
                new SimpleField("id", SearchFieldDataType.String) { IsKey = true, IsFilterable = true },
                new SearchableField("content"),
                new SearchableField("sourceDocument") { IsFilterable = true, IsFacetable = true },
                new SearchableField("sourceSection") { IsFilterable = true },
                new VectorSearchField("embedding", _embeddingDimensions, VectorSearchProfileName)
            },
            VectorSearch = new VectorSearch
            {
                Profiles =
                {
                    new VectorSearchProfile(VectorSearchProfileName, VectorSearchAlgorithmName)
                },
                Algorithms =
                {
                    new HnswAlgorithmConfiguration(VectorSearchAlgorithmName)
                    {
                        Parameters = new HnswParameters { Metric = VectorSearchAlgorithmMetric.Cosine }
                    }
                }
            }
        };

        await _indexClient.CreateIndexAsync(index, cancellationToken);
        Console.WriteLine($"Created index '{_indexName}' (cosine similarity, {_embeddingDimensions} dimensions).");
    }

    public async Task UpsertChunksAsync(IReadOnlyList<(DocumentChunk Chunk, float[] Embedding)> chunks, CancellationToken cancellationToken = default)
    {
        if (chunks.Count == 0)
        {
            return;
        }

        var searchClient = _indexClient.GetSearchClient(_indexName);
        var documents = chunks.Select(c => new SearchDocument
        {
            ["id"] = BuildStableId(c.Chunk),
            ["content"] = c.Chunk.Content,
            ["sourceDocument"] = c.Chunk.SourceDocument,
            ["sourceSection"] = c.Chunk.SourceSection,
            ["embedding"] = c.Embedding
        });

        await searchClient.MergeOrUploadDocumentsAsync(documents, cancellationToken: cancellationToken);
    }

    private static string BuildStableId(DocumentChunk chunk)
    {
        // Deterministic per (document, section, content) so re-running ingestion updates chunks
        // in place instead of duplicating them.
        var raw = $"{chunk.SourceDocument}|{chunk.SourceSection}|{chunk.Content}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }
}
