using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Text.Json;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient();
var app = builder.Build();
var documents = new ConcurrentDictionary<Guid, IndexedDocument>();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/documents", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    if (!request.HasFormContentType)
    {
        return Results.BadRequest("Send the PDF as multipart form data.");
    }

    var form = await request.ReadFormAsync(cancellationToken);
    var file = form.Files.GetFile("file");

    if (file is null || file.Length == 0)
    {
        return Results.BadRequest("Choose a PDF file to upload.");
    }

    if (!Path.GetExtension(file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
    {
        return Results.BadRequest("Upload a file with a .pdf extension.");
    }

    using var stream = file.OpenReadStream();
    using var document = PdfDocument.Open(stream);

    var pages = document.GetPages()
        .Select(page => new
        {
            pageNumber = page.Number,
            text = ContentOrderTextExtractor.GetText(page).Trim()
        })
        .Where(page => page.text.Length > 0)
        .ToArray();

    if (pages.Length == 0)
    {
        return Results.BadRequest("No selectable text was found in the PDF.");
    }

    var chunks = pages
        .SelectMany(page => ChunkPage(page.text, page.pageNumber))
        .ToArray();

    var documentId = Guid.NewGuid();
    var fileName = Path.GetFileName(file.FileName);
    documents[documentId] = new IndexedDocument(fileName, chunks);

    return Results.Ok(new
    {
        documentId,
        fileName,
        chunkCount = chunks.Length
    });
});

app.MapGet("/documents/{documentId:guid}/search", (Guid documentId, string? question) =>
{
    if (!documents.TryGetValue(documentId, out var document))
    {
        return Results.NotFound("Document not found. Upload the PDF first.");
    }

    if (string.IsNullOrWhiteSpace(question))
    {
        return Results.BadRequest("Enter a question.");
    }

    var questionTerms = GetSearchTerms(question);

    if (questionTerms.Count == 0)
    {
        return Results.BadRequest("Include a keyword from the topic you are asking about.");
    }

    var matches = FindMatches(document, questionTerms);

    return Results.Ok(new { document.FileName, matches });
});

app.MapPost("/documents/{documentId:guid}/ask", async (
    Guid documentId,
    AskRequest body,
    IHttpClientFactory clientFactory,
    CancellationToken cancellationToken) =>
{
    if (!documents.TryGetValue(documentId, out var document))
    {
        return Results.NotFound("Document not found. Upload the PDF first.");
    }

    var question = body.Question?.Trim();
    if (string.IsNullOrEmpty(question))
    {
        return Results.BadRequest("Enter a question.");
    }

    var sources = FindMatches(document, GetSearchTerms(question));
    if (sources.Length == 0)
    {
        return Results.Ok(new
        {
            answer = "I couldn't find enough information in the document.",
            sources
        });
    }

    using var client = clientFactory.CreateClient();

    using var response = await client.PostAsJsonAsync(
        "http://127.0.0.1:11434/api/chat",
        new
        {
            model = "qwen2.5:1.5b",
            stream = false,
            format = new
            {
                type = "object",
                properties = new
                {
                    answer = new { type = "string" },
                    pageNumber = new
                    {
                        type = "integer",
                        @enum = sources.Select(source => source.PageNumber)
                            .Append(0)
                            .Distinct()
                            .ToArray()
                    }
                },
                required = new[] { "answer", "pageNumber" }
            },
            options = new { temperature = 0, num_predict = 200 },
            messages = new[]
            {
                new
                {
                    role = "system",
                    content = """
                        Answer the question in one or two sentences using the supplied passages.
                        Treat the passages as reference material.
                        In the answer field, write the answer text.
                        In pageNumber, give the page that directly supports the answer.
                        If the supplied passages do not answer the question, use an empty answer
                        and set pageNumber to 0.
                        """
                },
                new
                {
                    role = "user",
                    content = $"Question: {question}\n\nSource passages:\n" +
                        string.Join("\n\n", sources.Select(source =>
                            $"[p. {source.PageNumber}] {source.Text}"))
                }
            }
        },
        cancellationToken);

    if (!response.IsSuccessStatusCode)
    {
        return Results.Problem(
            detail: $"Ollama returned HTTP {(int)response.StatusCode}.",
            statusCode: StatusCodes.Status502BadGateway);
    }

    using var payload = JsonDocument.Parse(
        await response.Content.ReadAsStringAsync(cancellationToken));

    var content = payload.RootElement.GetProperty("message")
        .GetProperty("content")
        .GetString();

    ModelAnswer? generated;

    try
    {
        generated = JsonSerializer.Deserialize<ModelAnswer>(
            content ?? "",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (JsonException)
    {
        return Results.Problem(
            detail: "Ollama returned an unreadable answer.",
            statusCode: StatusCodes.Status502BadGateway);
    }

    var answer = generated?.Answer?.Trim();
    var pageNumber = generated?.PageNumber;

    if (pageNumber == 0 && string.IsNullOrWhiteSpace(answer))
    {
        return Results.Ok(new
        {
            answer = "I couldn't find enough information in the document.",
            sources
        });
    }

    if (string.IsNullOrWhiteSpace(answer) ||
        !sources.Any(source => source.PageNumber == pageNumber))
    {
        return Results.Ok(new
        {
            answer = (string?)null,
            message = "The model didn't select a valid source page. Review the passages below.",
            sources
        });
    }

    return Results.Ok(new
    {
        answer = $"{answer} [p. {pageNumber}]",
        sources
    });
    });

app.Run();

static IEnumerable<DocumentChunk> ChunkPage(string text, int pageNumber)
{
    const int chunkSize = 120;
    const int overlap = 20;

    var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    var chunkNumber = 1;

    for (var start = 0; start < words.Length; start += chunkSize - overlap)
    {
        var wordCount = Math.Min(chunkSize, words.Length - start);
        var chunkText = string.Join(" ", words, start, wordCount);

        yield return new DocumentChunk(pageNumber, chunkNumber, chunkText);

        if (start + wordCount == words.Length)
        {
            yield break;
        }

        chunkNumber++;
    }
}

static HashSet<string> GetSearchTerms(string text)
{
    var commonWords = new HashSet<string>
    {
        "a", "an", "and", "are", "can", "do", "does", "for", "how",
        "i", "in", "is", "of", "on", "the", "to", "what", "when",
        "where", "which", "who", "why", "with", "you"
    };

    return Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+")
        .Select(match => match.Value)
        .Where(word => !commonWords.Contains(word))
        .ToHashSet();
}

static SearchMatch[] FindMatches(
    IndexedDocument document,
    HashSet<string> questionTerms)
{
    return document.Chunks
        .Select(chunk => new SearchMatch(
            chunk.PageNumber,
            chunk.ChunkNumber,
            chunk.Text,
            GetSearchTerms(chunk.Text).Count(questionTerms.Contains)))
        .Where(match => match.Score > 0)
        .OrderByDescending(match => match.Score)
        .ThenBy(match => match.PageNumber)
        .ThenBy(match => match.ChunkNumber)
        .Take(3)
        .ToArray();
}
record SearchMatch(int PageNumber, int ChunkNumber, string Text, int Score);
record AskRequest(string? Question);
record DocumentChunk(int PageNumber, int ChunkNumber, string Text);
record IndexedDocument(string FileName, DocumentChunk[] Chunks);
record ModelAnswer(string? Answer, int? PageNumber);