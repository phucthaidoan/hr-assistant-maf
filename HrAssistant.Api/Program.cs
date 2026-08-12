using HrAssistant.Api.Agents;
using HrAssistant.Api.Services;
using Azure;
using Azure.AI.OpenAI;
using Azure.Search.Documents;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);

// --- Configuration ---------------------------------------------------------
// Local dev: dotnet user-secrets set "AzureOpenAI:Endpoint" "https://<resource>.openai.azure.com/"  (etc.)
// Deployed:  App Service configuration / Key Vault references.
// appsettings.json ships these as "" rather than absent, so NullIfEmpty normalizes both "unset"
// shapes to null before the placeholder fallbacks below run.
static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

var azureOpenAiEndpoint = NullIfEmpty(builder.Configuration["AzureOpenAI:Endpoint"]);
var azureOpenAiApiKey = NullIfEmpty(builder.Configuration["AzureOpenAI:ApiKey"]);
var chatDeployment = NullIfEmpty(builder.Configuration["AzureOpenAI:ChatDeployment"]) ?? "gpt-4o";
var embeddingDeployment = NullIfEmpty(builder.Configuration["AzureOpenAI:EmbeddingDeployment"]) ?? "text-embedding-3-small";

var searchEndpoint = NullIfEmpty(builder.Configuration["AzureSearch:Endpoint"]);
var searchApiKey = NullIfEmpty(builder.Configuration["AzureSearch:ApiKey"]);
var searchIndexName = NullIfEmpty(builder.Configuration["AzureSearch:IndexName"]) ?? "hr-policies";

// So the chat UI can link each citation straight to the original file. Local-dev convenience —
// defaults to the repo's docs/sample-hr-policies folder; in a deployed environment this would
// point at wherever the ingested documents actually live (blob storage, etc.), not local disk.
var sourceDocumentsPath = Path.GetFullPath(
    NullIfEmpty(builder.Configuration["SourceDocuments:Path"])
    ?? Path.Combine(builder.Environment.ContentRootPath, "..", "docs", "sample-hr-policies"));

var missingConfig = new List<string>();
if (string.IsNullOrWhiteSpace(azureOpenAiEndpoint)) missingConfig.Add("AzureOpenAI:Endpoint");
if (string.IsNullOrWhiteSpace(azureOpenAiApiKey)) missingConfig.Add("AzureOpenAI:ApiKey");
if (string.IsNullOrWhiteSpace(searchEndpoint)) missingConfig.Add("AzureSearch:Endpoint");
if (string.IsNullOrWhiteSpace(searchApiKey)) missingConfig.Add("AzureSearch:ApiKey");

if (missingConfig.Count > 0)
{
    var message =
        $"Missing configuration: {string.Join(", ", missingConfig)}. " +
        "Set these via `dotnet user-secrets set \"<Key>\" \"<Value>\"` (see README) before calling /api/ask. " +
        "The app will still start so Swagger/build/tests work without live Azure resources.";
    Console.Error.WriteLine($"WARNING: {message}");
}

// --- Services ----------------------------------------------------------------
builder.Services.AddControllers();
builder.Services.AddOpenApi();

// AddApplicationInsightsTelemetry() throws on startup if no connection string is configured
// (APPLICATIONINSIGHTS_CONNECTION_STRING env var, or ApplicationInsights:ConnectionString), so
// only wire it up when one is actually present — keeps local dev/test working with zero Azure
// resources configured, per the README.
var appInsightsConnectionString =
    builder.Configuration["ApplicationInsights:ConnectionString"]
    ?? Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING");
if (!string.IsNullOrWhiteSpace(appInsightsConnectionString))
{
    builder.Services.AddApplicationInsightsTelemetry();
}

// Configurable so the deployed Static Web App's origin can be added via app settings
// (Cors:AllowedOrigins, comma-separated) without a code change; defaults to just the local
// Angular dev server.
var allowedOrigins = (NullIfEmpty(builder.Configuration["Cors:AllowedOrigins"]) ?? "http://localhost:4200")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowConfiguredOrigins", policy =>
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod());
});

// Microsoft Agent Framework: one AzureOpenAIClient backs the embedding generator and every chat
// agent, same Azure OpenAI resource as before. UsageLoggingChatClient is a DelegatingChatClient
// wrapped around the raw chat client *before* .AsAIAgent(...) turns it into a ChatClientAgent, so
// it fires for every agent run (see RagOrchestrator, which drives calls through agent.RunAsync).
builder.Services.AddSingleton(sp =>
    new AzureOpenAIClient(
        new Uri(azureOpenAiEndpoint ?? "https://placeholder.openai.azure.com/"),
        new AzureKeyCredential(azureOpenAiApiKey ?? "placeholder-key")));

builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
    sp.GetRequiredService<AzureOpenAIClient>()
      .GetEmbeddingClient(embeddingDeployment)
      .AsIEmbeddingGenerator());

// HrAgentSet: Router → (Answer + Verifier | ToolsAgent) — see RagOrchestrator for the
// orchestration and HrAgentInstructions for what each agent is told to do. All four share the
// same logged chat client; only ToolsAgent gets function-calling tools attached.
builder.Services.AddSingleton(sp =>
{
    IChatClient rawChatClient = sp.GetRequiredService<AzureOpenAIClient>().GetChatClient(chatDeployment).AsIChatClient();
    IChatClient loggedChatClient = new UsageLoggingChatClient(rawChatClient, sp.GetRequiredService<ILogger<UsageLoggingChatClient>>());
    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();

    return new HrAgentSet(
        Router: loggedChatClient.AsAIAgent(instructions: HrAgentInstructions.Router, name: "HrRouterAgent", loggerFactory: loggerFactory),
        Answer: loggedChatClient.AsAIAgent(instructions: RagOrchestrator.AgentInstructions, name: "HrPolicyAnswerAgent", loggerFactory: loggerFactory),
        Verifier: loggedChatClient.AsAIAgent(instructions: HrAgentInstructions.Verifier, name: "HrVerifierAgent", loggerFactory: loggerFactory),
        ToolsAgent: loggedChatClient.AsAIAgent(instructions: HrAgentInstructions.ToolsAgent, name: "HrToolsAgent", tools: HrToolsCatalog.BuildTools(), loggerFactory: loggerFactory));
});

builder.Services.AddSingleton(sp =>
    new SearchClient(
        new Uri(searchEndpoint ?? "https://placeholder.search.windows.net/"),
        searchIndexName,
        new AzureKeyCredential(searchApiKey ?? "placeholder-key")));

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IConversationStore, InMemoryConversationStore>();
builder.Services.AddSingleton<ISearchService, AzureAiSearchService>();
builder.Services.AddSingleton<IEmbeddingService, AzureOpenAiEmbeddingService>();
builder.Services.AddSingleton<IRagOrchestrator, RagOrchestrator>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors("AllowConfiguredOrigins");

if (Directory.Exists(sourceDocumentsPath))
{
    // Serves the raw PDFs/DOCX at GET /source-docs/<filename> — matches sourceDocument exactly
    // as ingested (see HrAssistant.Ingestion), so the UI can build a citation link with no extra
    // API surface. A plain <a href> download isn't a CORS-restricted request, so no CORS change
    // needed for this alongside the /api/ask policy above.
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(sourceDocumentsPath),
        RequestPath = "/source-docs"
    });
}
else
{
    Console.Error.WriteLine($"WARNING: SourceDocuments:Path '{sourceDocumentsPath}' doesn't exist — /source-docs links will 404.");
}

app.UseAuthorization();
app.MapControllers();

app.Run();

// Exposed for WebApplicationFactory-based integration tests, if added later.
public partial class Program { }
