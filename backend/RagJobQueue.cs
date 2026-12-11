using System.Threading.Channels;

namespace RagApp.Api;

public enum RagJobKind
{
    Ingest,
    Query
}

public sealed record RagJobRequest(
    Guid Id,
    RagJobKind Kind,
    string? PdfPath = null,
    string? SourceId = null,
    string? Question = null,
    int TopK = 5);

public sealed record RagJobStatus(
    Guid Id,
    string Type,
    string Status,
    DateTimeOffset UpdatedAt,
    object? Result = null,
    string? Error = null);

public sealed class RagJobQueue
{
    private readonly Channel<RagJobRequest> _channel = Channel.CreateBounded<RagJobRequest>(
        new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    public ValueTask EnqueueAsync(RagJobRequest job, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(job, cancellationToken);

    public IAsyncEnumerable<RagJobRequest> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

public sealed class RagJobStore
{
    private readonly Dictionary<Guid, RagJobStatus> _jobs = [];
    private readonly Lock _lock = new();

    public void Create(Guid id, string type)
    {
        lock (_lock)
        {
            _jobs[id] = new RagJobStatus(id, type, "queued", DateTimeOffset.UtcNow);
        }
    }

    public RagJobStatus? Get(Guid id)
    {
        lock (_lock)
        {
            return _jobs.GetValueOrDefault(id);
        }
    }

    public void MarkProcessing(Guid id) => Update(id, job => job with
    {
        Status = "processing",
        UpdatedAt = DateTimeOffset.UtcNow
    });

    public void MarkCompleted(Guid id, object result) => Update(id, job => job with
    {
        Status = "completed",
        Result = result,
        UpdatedAt = DateTimeOffset.UtcNow
    });

    public void MarkFailed(Guid id, string error) => Update(id, job => job with
    {
        Status = "failed",
        Error = error,
        UpdatedAt = DateTimeOffset.UtcNow
    });

    private void Update(Guid id, Func<RagJobStatus, RagJobStatus> update)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(id, out var job))
            {
                _jobs[id] = update(job);
            }
        }
    }
}

public sealed class RagWorker(
    RagJobQueue queue,
    RagJobStore jobs,
    RagPipeline pipeline,
    ILogger<RagWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.ReadAllAsync(stoppingToken))
        {
            jobs.MarkProcessing(job.Id);
            try
            {
                object result = job.Kind switch
                {
                    RagJobKind.Ingest => await pipeline.IngestAsync(
                        job.PdfPath!, job.SourceId!, stoppingToken),
                    RagJobKind.Query => await pipeline.QueryAsync(
                        job.Question!, job.TopK, stoppingToken),
                    _ => throw new InvalidOperationException($"Unsupported job type: {job.Kind}.")
                };
                jobs.MarkCompleted(job.Id, result);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "RAG job {JobId} failed", job.Id);
                jobs.MarkFailed(job.Id, exception.Message);
            }
        }
    }
}
