using Microsoft.ML.Tokenizers;

namespace HrAssistant.Ingestion.Chunking;

/// <summary>One section of an extracted document — a heading (or "Page N" for PDFs) plus the
/// raw text under it, before chunking.</summary>
public sealed record DocumentSection(string SectionName, string Text);

/// <summary>One ~300-token piece of a section, ready to be embedded and upserted.</summary>
public sealed record DocumentChunk(string SourceDocument, string SourceSection, string Content);

/// <summary>
/// Splits extracted document sections into ~300-token chunks with ~50-token overlap, using the
/// same cl100k_base tokenizer family as the Azure OpenAI embedding model, so "~300 tokens" is an
/// actual token count rather than a word-count approximation.
/// </summary>
public sealed class DocumentChunker
{
    private const int ChunkSizeTokens = 300;
    private const int OverlapTokens = 50;

    private readonly Tokenizer _tokenizer = TiktokenTokenizer.CreateForEncoding("cl100k_base");

    public IEnumerable<DocumentChunk> Chunk(string sourceDocument, IEnumerable<DocumentSection> sections)
    {
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section.Text))
            {
                continue;
            }

            foreach (var chunkText in ChunkText(section.Text))
            {
                yield return new DocumentChunk(sourceDocument, section.SectionName, chunkText);
            }
        }
    }

    private IEnumerable<string> ChunkText(string text)
    {
        var tokenIds = _tokenizer.EncodeToIds(text);
        if (tokenIds.Count == 0)
        {
            yield break;
        }

        var step = ChunkSizeTokens - OverlapTokens;
        for (var start = 0; start < tokenIds.Count; start += step)
        {
            var length = Math.Min(ChunkSizeTokens, tokenIds.Count - start);
            var slice = tokenIds.Skip(start).Take(length).ToArray();
            yield return _tokenizer.Decode(slice);

            if (start + length >= tokenIds.Count)
            {
                yield break;
            }
        }
    }
}
