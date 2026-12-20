using System.Collections.Concurrent;
using System.Text.Json;
using DOIFinder.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DOIFinder.Services;

public sealed class StorageOptions
{
    public string BasePath            { get; set; } = Path.Combine(AppContext.BaseDirectory, "storage");
    public string UploadsPath         => Path.Combine(BasePath, "uploads");
    public string OutputsPath         => Path.Combine(BasePath, "outputs");
    public string JobsPath            => Path.Combine(BasePath, "jobs");
    public string ReferencesPath      => Path.Combine(BasePath, "references");
    public string QueuePendingPath    => Path.Combine(BasePath, "queue", "pending");
    public string QueueProcessingPath => Path.Combine(BasePath, "queue", "processing");
    public string QueueCompletedPath  => Path.Combine(BasePath, "queue", "completed");

    public int JobTtlMinutes  { get; set; } = 1440;
    public int MaxStoredFiles { get; set; } = 20;
}

public sealed class JobStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly IOptionsMonitor<StorageOptions> _monitor;
    private StorageOptions _opts => _monitor.CurrentValue;

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _timers = new();

    public JobStore(IOptionsMonitor<StorageOptions> options)
    {
        _monitor = options;
        Directory.CreateDirectory(_opts.JobsPath);
        Directory.CreateDirectory(_opts.ReferencesPath);
        Directory.CreateDirectory(_opts.QueuePendingPath);
        Directory.CreateDirectory(_opts.QueueProcessingPath);
        Directory.CreateDirectory(_opts.QueueCompletedPath);
        Directory.CreateDirectory(_opts.UploadsPath);
        Directory.CreateDirectory(_opts.OutputsPath);
    }

    // ── Jobs ──────────────────────────────────────────────────────────────

    private string JobFilePath(Guid id) => Path.Combine(_opts.JobsPath, $"{id}.json");

    public Task SaveJobAsync(ProcessingJob job, CancellationToken ct = default) =>
        WriteJsonAsync(JobFilePath(job.Id), job, ct);

    public Task<ProcessingJob?> GetJobAsync(Guid jobId, CancellationToken ct = default) =>
        ReadJsonAsync<ProcessingJob>(JobFilePath(jobId), ct);

    public Task UpdateJobAsync(ProcessingJob job, CancellationToken ct = default) =>
        WriteJsonAsync(JobFilePath(job.Id), job, ct);

    public async IAsyncEnumerable<ProcessingJob> GetAllJobsAsync()
    {
        if (!Directory.Exists(_opts.JobsPath)) yield break;
        foreach (var file in Directory.EnumerateFiles(_opts.JobsPath, "*.json"))
        {
            var job = await ReadJsonAsync<ProcessingJob>(file, default);
            if (job is not null) yield return job;
        }
    }

    public int StoredJobCount() =>
        Directory.Exists(_opts.UploadsPath)
            ? Directory.EnumerateDirectories(_opts.UploadsPath).Count()
            : 0;

    // ── References ────────────────────────────────────────────────────────

    private string RefFilePath(Guid id) => Path.Combine(_opts.ReferencesPath, $"{id}.json");

    public Task SaveReferencesAsync(Guid jobId, IReadOnlyList<Reference> refs, CancellationToken ct = default) =>
        WriteJsonAsync(RefFilePath(jobId), refs, ct);

    public async Task<IReadOnlyList<Reference>> GetReferencesAsync(Guid jobId, CancellationToken ct = default) =>
        await ReadJsonAsync<List<Reference>>(RefFilePath(jobId), ct) ?? [];

    public Task UpdateReferencesAsync(Guid jobId, IReadOnlyList<Reference> refs, CancellationToken ct = default) =>
        WriteJsonAsync(RefFilePath(jobId), refs, ct);

    // ── Queue ─────────────────────────────────────────────────────────────

    public Task EnqueueAsync(Guid jobId, CancellationToken ct = default)
    {
        File.WriteAllText(Path.Combine(_opts.QueuePendingPath, $"{jobId}.job"), jobId.ToString());
        return Task.CompletedTask;
    }

    public Task<Guid?> TryClaimAsync(CancellationToken ct = default)
    {
        foreach (var file in Directory.EnumerateFiles(_opts.QueuePendingPath, "*.job").OrderBy(f => f))
        {
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id)) continue;
            var dst = Path.Combine(_opts.QueueProcessingPath, $"{id}.job");
            try
            {
                File.Move(file, dst, overwrite: false);
                return Task.FromResult<Guid?>(id);
            }
            catch (IOException) { /* another worker claimed it first */ }
        }
        return Task.FromResult<Guid?>(null);
    }

    public Task CompleteAsync(Guid jobId, CancellationToken ct = default)
    {
        var src = Path.Combine(_opts.QueueProcessingPath, $"{jobId}.job");
        var dst = Path.Combine(_opts.QueueCompletedPath,  $"{jobId}.job");
        if (File.Exists(src)) File.Move(src, dst, overwrite: true);
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(Guid jobId, CancellationToken ct = default)
    {
        var src = Path.Combine(_opts.QueueProcessingPath, $"{jobId}.job");
        var dst = Path.Combine(_opts.QueuePendingPath,    $"{jobId}.job");
        if (File.Exists(src)) File.Move(src, dst, overwrite: true);
        return Task.CompletedTask;
    }

    public async Task RecoverAsync(ILogger logger, CancellationToken ct = default)
    {
        foreach (var file in Directory.EnumerateFiles(_opts.QueueProcessingPath, "*.job"))
        {
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id)) continue;
            var job = await GetJobAsync(id, ct);
            if (job is null) continue;

            if (job.Status is JobStatus.Completed or JobStatus.Failed)
            {
                File.Move(file, Path.Combine(_opts.QueueCompletedPath, $"{id}.job"), overwrite: true);
                continue;
            }

            logger.LogWarning("Recovering abandoned job {JobId}", id);
            job.Status       = JobStatus.Pending;
            job.ErrorMessage = null;
            await UpdateJobAsync(job, ct);
            File.Move(file, Path.Combine(_opts.QueuePendingPath, $"{id}.job"), overwrite: true);
        }
    }

    // ── Expiry ────────────────────────────────────────────────────────────

    public void ScheduleExpiry(Guid jobId, DateTimeOffset expiresAt, ILogger logger)
    {
        if (_timers.TryRemove(jobId, out var old))
            old.Cancel();

        var delay = expiresAt - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero)
        {
            DeleteJobFiles(jobId, logger);
            return;
        }

        var cts = new CancellationTokenSource();
        _timers[jobId] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token);
                _timers.TryRemove(jobId, out _);
                DeleteJobFiles(jobId, logger);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { logger.LogError(ex, "Expiry timer faulted for job {JobId}", jobId); }
        });

        logger.LogInformation("Job {JobId} files will be deleted at {ExpiresAt}", jobId, expiresAt);
    }

    public void CancelExpiry(Guid jobId)
    {
        if (_timers.TryRemove(jobId, out var cts))
            cts.Cancel();
    }

    public int GetTtlMinutes() => _opts.JobTtlMinutes;

    private void DeleteJobFiles(Guid jobId, ILogger logger)
    {
        logger.LogInformation("TTL expired — deleting files for job {JobId}", jobId);
        TryDelete(Path.Combine(_opts.UploadsPath,        jobId.ToString()), logger);
        TryDelete(Path.Combine(_opts.OutputsPath,        jobId.ToString()), logger);
        TryDelete(Path.Combine(_opts.JobsPath,           $"{jobId}.json"),  logger);
        TryDelete(Path.Combine(_opts.ReferencesPath,     $"{jobId}.json"),  logger);
        TryDelete(Path.Combine(_opts.QueueCompletedPath, $"{jobId}.job"),   logger);
    }

    private static void TryDelete(string path, ILogger logger)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Failed to delete {Path}", path); }
    }

    // ── JSON helpers ──────────────────────────────────────────────────────

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(fs, value, JsonOpts, ct);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return default;
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await JsonSerializer.DeserializeAsync<T>(fs, JsonOpts, ct);
    }
}

// ── Startup: re-arm timers for terminal jobs that survived a restart ──────────
public sealed class JobExpiryService : IHostedService
{
    private readonly JobStore _store;
    private readonly ILogger<JobExpiryService> _logger;

    public JobExpiryService(JobStore store, ILogger<JobExpiryService> logger)
    {
        _store  = store;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await foreach (var job in _store.GetAllJobsAsync())
        {
            if (job.Status is not (JobStatus.Completed or JobStatus.Failed)) continue;
            if (job.ExpiresAt is null) continue;

            var completedAt = job.CompletedAt ?? job.CreatedAt;
            var maxAllowed  = completedAt.AddMinutes(_store.GetTtlMinutes());

            if (job.ExpiresAt.Value > maxAllowed)
            {
                job.ExpiresAt = maxAllowed;
                await _store.UpdateJobAsync(job, CancellationToken.None);
            }

            _store.ScheduleExpiry(job.Id, job.ExpiresAt.Value, _logger);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
