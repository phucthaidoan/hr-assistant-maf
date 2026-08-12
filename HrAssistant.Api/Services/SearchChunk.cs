namespace HrAssistant.Api.Services;

/// <summary>One retrieved chunk from the "hr-policies" Azure AI Search vector index.</summary>
public sealed record SearchChunk(string Id, string Content, string SourceDocument, string SourceSection);
