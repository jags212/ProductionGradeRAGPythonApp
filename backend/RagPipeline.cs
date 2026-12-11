using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig;

namespace RagApp.Api;

public sealed record IngestResult(int Ingested);
public sealed record QueryResult(string Answer, IReadOnlyList<string> Sources, int NumContexts);

public sealed class RagPipeline(
    IHttpClientFactory clients,
    IConfiguration configuration)
{
    private const int EmbeddingDimensions = 3072;
    private const int ChunkSize = 1000;
    private const int ChunkOverlap = 200;
    private const string CollectionName = "docs";
    private const string EmbeddingModel = "text-embedding-3-large";
    private const string ChatModel = "gpt-4o-mini";

    public async Task<IngestResult> IngestAsync(
        string pdfPath,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var chunks = ReadChunks(pdfPath);
        if (chunks.Count == 0)
        {
            throw new InvalidDataException("The PDF contains no extractable text.");
        }

        var vectors = await EmbedAsync(chunks, cancellationToken);
        await EnsureCollectionAsync(cancellationToken);

        var points = chunks.Select((text, index) => new
        {
            id = CreateChunkId(sourceId, index),
            vector = vectors[index],
            payload = new { source = sourceId, text }
        }).ToArray();

        foreach (var batch in points.Chunk(64))
        {
            using var response = await QdrantRequestAsync(
                HttpMethod.Put,
                $"collections/{CollectionName}/points?wait=true",
                new { points = batch },
                cancellationToken);
            await EnsureSuccessAsync(response, "Qdrant upsert");
        }

        return new IngestResult(chunks.Count);
    }

    public async Task<QueryResult> QueryAsync(
        string question,
        int topK,
        CancellationToken cancellationToken)
    {
        var queryVector = (await EmbedAsync([question], cancellationToken))[0];
        using var searchResponse = await QdrantRequestAsync(
            HttpMethod.Post,
            $"collections/{CollectionName}/points/query",
            new { query = queryVector, limit = topK, with_payload = true },
            cancellationToken);
        await EnsureSuccessAsync(searchResponse, "Qdrant search");

        using var searchJson = await JsonDocument.ParseAsync(
            await searchResponse.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var points = searchJson.RootElement.GetProperty("result").GetProperty("points");
        var contexts = new List<string>();
        var sources = new HashSet<string>(StringComparer.Ordinal);

        foreach (var point in points.EnumerateArray())
        {
            if (!point.TryGetProperty("payload", out var payload))
            {
                continue;
            }

            var text = payload.TryGetProperty("text", out var textValue) ? textValue.GetString() : null;
            var source = payload.TryGetProperty("source", out var sourceValue) ? sourceValue.GetString() : null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                contexts.Add(text);
                if (!string.IsNullOrWhiteSpace(source))
                {
                    sources.Add(source);
                }
            }
        }

        var contextBlock = string.Join("\n\n", contexts.Select(context => $"- {context}"));
        var prompt = $"Use the following context to answer the question.\n\nContext:\n{contextBlock}\n\nQuestion: {question}\nAnswer concisely using the context above.";
        using var answerResponse = await OpenAiRequestAsync(
            "chat/completions",
            new
            {
                model = ChatModel,
                max_tokens = 1024,
                temperature = 0.2,
                messages = new object[]
                {
                    new { role = "system", content = "You answer questions using only the provided context." },
                    new { role = "user", content = prompt }
                }
            },
            cancellationToken);
        await EnsureSuccessAsync(answerResponse, "OpenAI chat completion");

        using var answerJson = await JsonDocument.ParseAsync(
            await answerResponse.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var answer = answerJson.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()?.Trim() ?? string.Empty;

        return new QueryResult(answer, sources.ToArray(), contexts.Count);
    }

    private async Task<List<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var vectors = new List<float[]>(texts.Count);
        foreach (var batch in texts.Chunk(64))
        {
            using var response = await OpenAiRequestAsync(
                "embeddings",
                new { model = EmbeddingModel, input = batch },
                cancellationToken);
            await EnsureSuccessAsync(response, "OpenAI embeddings");

            using var json = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            var embedded = json.RootElement.GetProperty("data")
                .EnumerateArray()
                .OrderBy(item => item.GetProperty("index").GetInt32())
                .Select(item => item.GetProperty("embedding")
                    .EnumerateArray()
                    .Select(value => value.GetSingle())
                    .ToArray());
            vectors.AddRange(embedded);
        }

        return vectors;
    }

    private async Task EnsureCollectionAsync(CancellationToken cancellationToken)
    {
        using var getResponse = await QdrantRequestAsync(
            HttpMethod.Get,
            $"collections/{CollectionName}",
            body: null,
            cancellationToken);
        if (getResponse.IsSuccessStatusCode)
        {
            return;
        }

        if (getResponse.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            await EnsureSuccessAsync(getResponse, "Qdrant collection check");
        }

        using var createResponse = await QdrantRequestAsync(
            HttpMethod.Put,
            $"collections/{CollectionName}",
            new { vectors = new { size = EmbeddingDimensions, distance = "Cosine" } },
            cancellationToken);
        await EnsureSuccessAsync(createResponse, "Qdrant collection creation");
    }

    private async Task<HttpResponseMessage> OpenAiRequestAsync(
        string endpoint,
        object body,
        CancellationToken cancellationToken)
    {
        var apiKey = configuration["OPENAI_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Set the OPENAI_API_KEY environment variable before using the RAG API.");
        }

        var client = clients.CreateClient("OpenAI");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.openai.com/v1/{endpoint}")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return await client.SendAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> QdrantRequestAsync(
        HttpMethod method,
        string endpoint,
        object? body,
        CancellationToken cancellationToken)
    {
        var client = clients.CreateClient("Qdrant");
        using var request = new HttpRequestMessage(method, endpoint);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var apiKey = configuration["QDRANT_API_KEY"];
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Add("api-key", apiKey);
        }

        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var details = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException(
            $"{operation} failed with {(int)response.StatusCode} ({response.StatusCode}): {details}",
            inner: null,
            response.StatusCode);
    }

    private static List<string> ReadChunks(string pdfPath)
    {
        using var document = PdfDocument.Open(pdfPath);
        var chunks = new List<string>();
        foreach (var page in document.GetPages())
        {
            var text = page.Text;
            var start = 0;
            while (start < text.Length)
            {
                var end = Math.Min(start + ChunkSize, text.Length);
                if (end < text.Length)
                {
                    var boundary = text.LastIndexOfAny([' ', '\n', '\r', '\t'], end - 1, end - start);
                    if (boundary > start + ChunkSize / 2)
                    {
                        end = boundary;
                    }
                }

                var chunk = text[start..end].Trim();
                if (!string.IsNullOrWhiteSpace(chunk))
                {
                    chunks.Add(chunk);
                }

                if (end >= text.Length)
                {
                    break;
                }

                start = Math.Max(start + 1, end - ChunkOverlap);
            }
        }

        return chunks;
    }

    private static Guid CreateChunkId(string sourceId, int index)
    {
        var namespaceId = Guid.Parse("6ba7b811-9dad-11d1-80b4-00c04fd430c8");
        Span<byte> namespaceBytes = stackalloc byte[16];
        namespaceId.TryWriteBytes(namespaceBytes, bigEndian: true, out _);
        var nameBytes = Encoding.UTF8.GetBytes($"{sourceId}:{index}");
        var input = new byte[namespaceBytes.Length + nameBytes.Length];
        namespaceBytes.CopyTo(input);
        nameBytes.CopyTo(input.AsSpan(namespaceBytes.Length));

        var hash = SHA1.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
