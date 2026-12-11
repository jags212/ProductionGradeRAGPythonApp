using System.Text;
using Microsoft.AspNetCore.Http.Features;
using RagApp.Api;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 26 * 1024 * 1024);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 26 * 1024 * 1024);
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
    policy.WithOrigins(builder.Configuration["Frontend:Origin"] ?? "http://localhost:4200")
        .AllowAnyHeader()
        .AllowAnyMethod()));
builder.Services.AddHttpClient("OpenAI");
builder.Services.AddHttpClient("Qdrant", client =>
{
    var url = builder.Configuration["Qdrant:Url"] ?? "http://localhost:6333";
    client.BaseAddress = new Uri(url.EndsWith('/') ? url : $"{url}/");
    client.Timeout = TimeSpan.FromMinutes(2);
});
builder.Services.AddSingleton<RagJobStore>();
builder.Services.AddSingleton<RagJobQueue>();
builder.Services.AddSingleton<RagPipeline>();
builder.Services.AddHostedService<RagWorker>();

var app = builder.Build();

app.UseCors("Frontend");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference("/swagger", options => options.WithTitle("RAG PDF API"));
}

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }))
    .WithName("GetHealth")
    .WithSummary("Check API health");

app.MapPost("/api/ingest", async (
    IFormFile file,
    RagJobStore jobs,
    RagJobQueue queue,
    IWebHostEnvironment environment,
    CancellationToken cancellationToken) =>
{
    if (file.Length == 0 || file.Length > 25 * 1024 * 1024)
    {
        return Results.BadRequest(new { error = "Choose a PDF smaller than 25 MB." });
    }

    if (!Path.GetExtension(file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
    {
        return Results.BadRequest(new { error = "Only PDF files are supported." });
    }

    var jobId = Guid.NewGuid();
    var uploadDirectory = Path.Combine(environment.ContentRootPath, "uploads");
    Directory.CreateDirectory(uploadDirectory);
    var pdfPath = Path.Combine(uploadDirectory, $"{jobId:N}.pdf");

    await using (var destination = File.Create(pdfPath))
    {
        await file.CopyToAsync(destination, cancellationToken);
    }

    var signature = new byte[5];
    bool isPdf;
    await using (var source = File.OpenRead(pdfPath))
    {
        var bytesRead = await source.ReadAsync(signature, cancellationToken);
        isPdf = bytesRead == signature.Length && Encoding.ASCII.GetString(signature) == "%PDF-";
    }

    if (!isPdf)
    {
        File.Delete(pdfPath);
        return Results.BadRequest(new { error = "The uploaded file is not a valid PDF." });
    }

    jobs.Create(jobId, "ingest");
    await queue.EnqueueAsync(new RagJobRequest(
        jobId,
        RagJobKind.Ingest,
        PdfPath: pdfPath,
        SourceId: Path.GetFileName(file.FileName)), cancellationToken);

    return Results.Accepted($"/api/jobs/{jobId}", new { jobId });
})
    .WithName("IngestPdf")
    .WithSummary("Upload and index a PDF")
    .WithDescription("Accepts a PDF file up to 25 MB and queues it for indexing. Poll the returned job ID to track progress.")
    .DisableAntiforgery();

app.MapPost("/api/query", async (
    QueryRequest request,
    RagJobStore jobs,
    RagJobQueue queue,
    CancellationToken cancellationToken) =>
{
    var question = request.Question?.Trim();
    if (string.IsNullOrWhiteSpace(question))
    {
        return Results.BadRequest(new { error = "Enter a question." });
    }

    if (request.TopK is < 1 or > 20)
    {
        return Results.BadRequest(new { error = "topK must be between 1 and 20." });
    }

    var jobId = Guid.NewGuid();
    jobs.Create(jobId, "query");
    await queue.EnqueueAsync(new RagJobRequest(
        jobId,
        RagJobKind.Query,
        Question: question,
        TopK: request.TopK), cancellationToken);

    return Results.Accepted($"/api/jobs/{jobId}", new { jobId });
})
    .WithName("QueryDocuments")
    .WithSummary("Ask a question about indexed documents")
    .WithDescription("Queues a retrieval-augmented question and returns a job ID to poll for the answer.");

app.MapGet("/api/jobs/{id:guid}", (Guid id, RagJobStore jobs) =>
    jobs.Get(id) is { } job ? Results.Ok(job) : Results.NotFound())
    .WithName("GetJob")
    .WithSummary("Get the status or result of a background job");

app.Run();

public sealed record QueryRequest(string? Question, int TopK = 5);
