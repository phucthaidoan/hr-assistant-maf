using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace HrAssistant.Ingestion.Chunking;

/// <summary>Extracts plain text from a PDF or DOCX file, split into sections. DOCX sections are
/// delimited by Heading-style paragraphs (falls back to a single "Document" section if there are
/// none); PDF sections are delimited by page, since PdfPig gives us page-level text but not
/// heading semantics without a layout model.</summary>
public static class DocumentExtractor
{
    public static IReadOnlyList<DocumentSection> Extract(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension switch
        {
            ".pdf" => ExtractPdf(filePath),
            ".docx" => ExtractDocx(filePath),
            _ => throw new NotSupportedException($"Unsupported document type '{extension}'. Only .pdf and .docx are supported.")
        };
    }

    private static IReadOnlyList<DocumentSection> ExtractPdf(string filePath)
    {
        using var pdf = PdfDocument.Open(filePath);
        var sections = new List<DocumentSection>();

        foreach (var page in pdf.GetPages())
        {
            var text = page.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                sections.Add(new DocumentSection($"Page {page.Number}", text));
            }
        }

        return sections;
    }

    private static IReadOnlyList<DocumentSection> ExtractDocx(string filePath)
    {
        using var wordDocument = WordprocessingDocument.Open(filePath, isEditable: false);
        var body = wordDocument.MainDocumentPart?.Document?.Body;
        if (body is null)
        {
            return [];
        }

        var sections = new List<DocumentSection>();
        var currentSectionName = "Document";
        var currentText = new System.Text.StringBuilder();

        void FlushSection()
        {
            if (currentText.Length > 0)
            {
                sections.Add(new DocumentSection(currentSectionName, currentText.ToString()));
                currentText.Clear();
            }
        }

        foreach (var paragraph in body.Elements<Paragraph>())
        {
            var paragraphText = paragraph.InnerText;
            if (string.IsNullOrWhiteSpace(paragraphText))
            {
                continue;
            }

            if (IsHeading(paragraph))
            {
                FlushSection();
                currentSectionName = paragraphText.Trim();
            }
            else
            {
                currentText.AppendLine(paragraphText);
            }
        }

        FlushSection();
        return sections;
    }

    private static bool IsHeading(Paragraph paragraph)
    {
        var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        return styleId is not null && styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase);
    }
}
