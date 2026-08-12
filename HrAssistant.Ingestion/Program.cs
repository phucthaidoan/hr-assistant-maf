using Azure;
using Azure.AI.OpenAI;
using HrAssistant.Ingestion;
using HrAssistant.Ingestion.Chunking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

// HrAssistant.Ingestion — run once (not part of the live app) to (re)populate the "hr-policies"
// Azure AI Search index from a local folder of HR policy PDFs/DOCX files.
//
// Usage:
//   dotnet run -- "../docs/sample-hr-policies"
//   dotnet run -- "../docs/sample-hr-policies" --recreate-index
//
// Configuration (dotnet user-secrets set, or environment variables AzureOpenAI__Endpoint etc.):
//   AzureOpenAI:Endpoint, AzureOpenAI:ApiKey, AzureOpenAI:EmbeddingDeployment
//   AzureSearch:Endpoint, AzureSearch:ApiKey, AzureSearch:IndexName

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddUserSecrets<Program>(optional: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args)
    .Build();

var positionalArgs = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
var folderPath = positionalArgs.Length > 0 ? positionalArgs[0] : configuration["DocsFolder"];
var recreateIndex = args.Contains("--recreate-index");

if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
{
    Console.Error.WriteLine(
        "Usage: dotnet run -- <folder-of-pdf-and-docx-files> [--recreate-index]\n" +
        $"Folder not found: '{folderPath}'");
    return 1;
}

var azureOpenAiEndpoint = configuration["AzureOpenAI:Endpoint"];
var azureOpenAiApiKey = configuration["AzureOpenAI:ApiKey"];
var embeddingDeployment = configuration["AzureOpenAI:EmbeddingDeployment"] ?? "text-embedding-3-small";
var searchEndpoint = configuration["AzureSearch:Endpoint"];
var searchApiKey = configuration["AzureSearch:ApiKey"];
var indexName = configuration["AzureSearch:IndexName"] ?? "hr-policies";

var missing = new List<string>();
if (string.IsNullOrWhiteSpace(azureOpenAiEndpoint)) missing.Add("AzureOpenAI:Endpoint");
if (string.IsNullOrWhiteSpace(azureOpenAiApiKey)) missing.Add("AzureOpenAI:ApiKey");
if (string.IsNullOrWhiteSpace(searchEndpoint)) missing.Add("AzureSearch:Endpoint");
if (string.IsNullOrWhiteSpace(searchApiKey)) missing.Add("AzureSearch:ApiKey");
if (missing.Count > 0)
{
    Console.Error.WriteLine(
        $"Missing configuration: {string.Join(", ", missing)}.\n" +
        "Set these with, e.g.:\n" +
        "  dotnet user-secrets set \"AzureOpenAI:Endpoint\" \"https://<resource>.openai.azure.com/\"\n" +
        "See the top-level README for the full list.");
    return 1;
}

// Azure OpenAI embedding generator — the same connector HrAssistant.Api uses at query time, so
// index-time and query-time embeddings come from the identical deployment.
var azureOpenAiClient = new AzureOpenAIClient(new Uri(azureOpenAiEndpoint!), new AzureKeyCredential(azureOpenAiApiKey!));
IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator =
    azureOpenAiClient.GetEmbeddingClient(embeddingDeployment).AsIEmbeddingGenerator();

// text-embedding-3-small produces 1536-dimensional vectors.
const int EmbeddingDimensions = 1536;

var indexBuilder = new IndexBuilder(
    new Uri(searchEndpoint!),
    new AzureKeyCredential(searchApiKey!),
    indexName,
    EmbeddingDimensions);

if (recreateIndex)
{
    Console.WriteLine($"--recreate-index passed: deleting '{indexName}' if it exists...");
    await indexBuilder.DeleteIndexIfExistsAsync();
}

await indexBuilder.EnsureIndexExistsAsync();

var chunker = new DocumentChunker();
var files = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
    .Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
    .OrderBy(f => f)
    .ToList();

if (files.Count == 0)
{
    Console.Error.WriteLine($"No .pdf or .docx files found in '{folderPath}'.");
    return 1;
}

Console.WriteLine($"Found {files.Count} document(s) in '{folderPath}'.");

var totalChunks = 0;
foreach (var file in files)
{
    var documentName = Path.GetFileName(file);
    Console.WriteLine($"Processing '{documentName}'...");

    var sections = DocumentExtractor.Extract(file);
    var chunks = chunker.Chunk(documentName, sections).ToList();

    if (chunks.Count == 0)
    {
        Console.WriteLine($"  No extractable text found in '{documentName}'; skipping.");
        continue;
    }

    var chunksWithEmbeddings = new List<(DocumentChunk Chunk, float[] Embedding)>(chunks.Count);
    foreach (var chunk in chunks)
    {
        var embedding = await embeddingGenerator.GenerateAsync(chunk.Content);
        chunksWithEmbeddings.Add((chunk, embedding.Vector.ToArray()));
    }

    await indexBuilder.UpsertChunksAsync(chunksWithEmbeddings);
    Console.WriteLine($"  Upserted {chunksWithEmbeddings.Count} chunk(s) from '{documentName}'.");
    totalChunks += chunksWithEmbeddings.Count;
}

Console.WriteLine($"Done. Upserted {totalChunks} chunk(s) total from {files.Count} document(s) into index '{indexName}'.");
return 0;
