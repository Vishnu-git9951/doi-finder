using DOIFinder.Models;
using DOIFinder.Services;
using Microsoft.AspNetCore.Mvc;

namespace DOIFinder.Controllers;

/// <summary>Serves the job progress view and the job status/retry API endpoints.</summary>
public sealed class JobsController : Controller
{
    private readonly JobStore _store;

    public JobsController(JobStore store) => _store = store;

    /// <summary>Renders the job details/progress page for a given jobId.</summary>
    [HttpGet("/jobs/{jobId:guid}")]
    public IActionResult Details(Guid jobId) => View(jobId);

    /// <summary>Returns current job status and progress counters as JSON.</summary>
    [HttpGet("/api/jobs/{jobId:guid}")]
    public async Task<IActionResult> GetStatus(Guid jobId, CancellationToken ct)
    {
        var job = await _store.GetJobAsync(jobId, ct);
        if (job is null) return NotFound();

        return Ok(new
        {
            jobId     = job.Id,
            status    = job.Status.ToString(),
            total     = job.TotalReferences,
            processed = job.ProcessedReferences,
            failed    = job.FailedReferences,
            completed = job.Status is JobStatus.Completed or JobStatus.Failed,
            error     = job.ErrorMessage,
            expiresAt = job.ExpiresAt
        });
    }

    [HttpGet("/api/jobs/{jobId:guid}/references")]
    public async Task<IActionResult> GetReferences(Guid jobId, CancellationToken ct)
    {
        var job = await _store.GetJobAsync(jobId, ct);
        if (job is null) return NotFound();
        var refs = await _store.GetReferencesAsync(jobId, ct);
        return Ok(refs.Select(r => new
        {
            index  = r.Index + 1,
            text   = r.Text,
            doi    = r.Doi,
            status = r.MatchStatus.ToString()
        }));
    }

    /// <summary>
    /// Re-queues a failed job for reprocessing.
    /// IgnoreAntiforgeryToken is intentional — JSON API endpoint consumed by fetch()
    /// with Accept: application/json; CORS preflight prevents simple-request CSRF.
    /// </summary>
    [HttpPost("/api/jobs/{jobId:guid}/retry")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Retry(Guid jobId, CancellationToken ct)
    {
        var job = await _store.GetJobAsync(jobId, ct);
        if (job is null || job.Status != JobStatus.Failed)
            return BadRequest(new { error = "Job cannot be retried." });

        job.Status              = JobStatus.Pending;
        job.ErrorMessage        = null;
        job.ProcessedReferences = 0;
        job.FailedReferences    = 0;
        job.ExpiresAt           = null;
        job.RetryCount++;

        _store.CancelExpiry(job.Id); // cancel the pending deletion timer before re-queuing
        await _store.UpdateJobAsync(job, ct);
        await _store.EnqueueAsync(job.Id, ct);
        return Ok();
    }
}
