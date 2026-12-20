using DOIFinder.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DOIFinder.Services;

public sealed class WorkerSettings
{
    public int MaxConcurrentJobs           { get; set; } = 15;
    public int MaxParallelReferencesPerJob { get; set; } = 8;
    public int QueuePollingIntervalSeconds { get; set; } = 1;
}

public sealed class JobProcessor
{
    private readonly JobStore _store;
    private readonly CrossrefService _crossref;
    private readonly DocumentProcessor _docProcessor;
    private readonly FileStorage _fileStorage;
    private readonly ILogger<JobProcessor> _logger;

    public JobProcessor(
        JobStore store,
        CrossrefService crossref,
        DocumentProcessor docProcessor,
        FileStorage fileStorage,
        ILogger<JobProcessor> logger)
    {
        _store        = store;
        _crossref     = crossref;
        _docProcessor = docProcessor;
        _fileStorage  = fileStorage;
        _logger       = logger;
    }

    public async Task ProcessAsync(Guid jobId, int maxParallelReferences, CancellationToken ct)
    {
        var job = await _store.GetJobAsync(jobId, ct)
            ?? throw new InvalidOperationException($"Job {jobId} not found.");

        job.Status    = JobStatus.Processing;
        job.StartedAt = DateTimeOffset.UtcNow;
        await _store.UpdateJobAsync(job, ct);

        var references = (await _store.GetReferencesAsync(jobId, ct)).ToList();

        Interlocked.Exchange(ref CrossrefService._nextDispatchTicks, 0);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var linkedCts  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var jobCt = linkedCts.Token;

        int processed = 0, failed = 0;

        using var flushCts = new CancellationTokenSource();
        var flushTask = Task.Run(async () =>
        {
            while (!flushCts.Token.IsCancellationRequested)
            {
                try { await Task.Delay(2_000, flushCts.Token); } catch (OperationCanceledException) { break; }
                job.ProcessedReferences = Volatile.Read(ref processed);
                job.FailedReferences    = Volatile.Read(ref failed);
                try { await _store.UpdateJobAsync(job, CancellationToken.None); } catch { /* best-effort */ }
            }
        });

        await Parallel.ForEachAsync(references, new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallelReferences,
            CancellationToken      = jobCt
        }, async (reference, token) =>
        {
            // Skip Crossref if DOI was already embedded in the input document
            if (reference.MatchStatus == MatchStatus.Found)
            {
                Interlocked.Increment(ref processed);
                return;
            }

            try
            {
                var lookup = await _crossref.LookupAsync(reference.Text, token);
                var doi    = lookup.Doi?.Trim().TrimEnd('.', ',', ';', ')', ']');
                if (lookup.Status == MatchStatus.Found && !string.IsNullOrWhiteSpace(doi))
                {
                    reference.Doi         = doi;
                    reference.MatchStatus = MatchStatus.Found;
                    _logger.LogInformation("DOI found for ref {Index}: {Doi}", reference.Index + 1, doi);
                }
                else
                {
                    reference.MatchStatus = MatchStatus.Failed;
                    Interlocked.Increment(ref failed);
                    _logger.LogWarning("No DOI found for ref {Index}: {Text}", reference.Index + 1, reference.Text[..Math.Min(60, reference.Text.Length)]);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DOI lookup failed for reference index {Index}", reference.Index);
                reference.MatchStatus = MatchStatus.Failed;
                Interlocked.Increment(ref failed);
            }
            Interlocked.Increment(ref processed);
        });

        await flushCts.CancelAsync();
        await flushTask.ConfigureAwait(false);

        job.ProcessedReferences = processed;
        job.FailedReferences    = failed;

        await _store.UpdateReferencesAsync(jobId, references, jobCt);

        using var outputStream = new MemoryStream();
        await _docProcessor.WriteOutputAsync(references, outputStream, jobCt);
        outputStream.Position = 0;
        await _fileStorage.SaveOutputAsync(jobId, outputStream, jobCt);

        job.Status      = JobStatus.Completed;
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.ExpiresAt   = job.CompletedAt.Value.AddMinutes(_store.GetTtlMinutes());
        await _store.UpdateJobAsync(job, jobCt);
        _store.ScheduleExpiry(job.Id, job.ExpiresAt.Value, _logger);
    }
}

public sealed class BackgroundWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly JobStore _store;
    private readonly WorkerSettings _settings;
    private readonly ILogger<BackgroundWorker> _logger;

    public BackgroundWorker(
        IServiceScopeFactory scopeFactory,
        JobStore store,
        IOptions<WorkerSettings> settings,
        ILogger<BackgroundWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _store        = store;
        _settings     = settings.Value;
        _logger       = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("BackgroundWorker starting — recovering abandoned jobs...");
        await _store.RecoverAsync(_logger, stoppingToken);

        var semaphore   = new SemaphoreSlim(_settings.MaxConcurrentJobs, _settings.MaxConcurrentJobs);
        var activeTasks = new List<Task>();

        while (!stoppingToken.IsCancellationRequested)
        {
            activeTasks.RemoveAll(t => t.IsCompleted);

            if (activeTasks.Count < _settings.MaxConcurrentJobs)
            {
                var jobId = await _store.TryClaimAsync(stoppingToken);
                if (jobId.HasValue)
                {
                    await semaphore.WaitAsync(stoppingToken);
                    var capturedId = jobId.Value;
                    activeTasks.Add(Task.Run(async () =>
                    {
                        try { await ExecuteJobAsync(capturedId, stoppingToken); }
                        finally { semaphore.Release(); }
                    }, stoppingToken));
                    continue;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(_settings.QueuePollingIntervalSeconds), stoppingToken);
        }

        if (activeTasks.Count > 0)
        {
            _logger.LogInformation("Waiting for {Count} active jobs to finish...", activeTasks.Count);
            await Task.WhenAll(activeTasks);
        }
    }

    private async Task ExecuteJobAsync(Guid jobId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var processor   = scope.ServiceProvider.GetRequiredService<JobProcessor>();

        try
        {
            _logger.LogInformation("Starting job {JobId}", jobId);
            await processor.ProcessAsync(jobId, _settings.MaxParallelReferencesPerJob, ct);
            await _store.CompleteAsync(jobId, ct);
            _logger.LogInformation("Completed job {JobId}", jobId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Job {JobId} cancelled — releasing back to queue", jobId);
            await _store.ReleaseAsync(jobId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job {JobId} failed", jobId);
            var job = await _store.GetJobAsync(jobId, CancellationToken.None);
            if (job is not null)
            {
                job.Status       = JobStatus.Failed;
                job.ErrorMessage = ex is OperationCanceledException ? "Job timed out" : ex.Message;
                job.CompletedAt  = DateTimeOffset.UtcNow;
                job.ExpiresAt    = job.CompletedAt.Value.AddMinutes(_store.GetTtlMinutes());
                await _store.UpdateJobAsync(job, CancellationToken.None);
                _store.ScheduleExpiry(job.Id, job.ExpiresAt.Value, _logger);
            }
            await _store.CompleteAsync(jobId, CancellationToken.None);
        }
    }
}
