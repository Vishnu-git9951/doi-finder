using DOIFinder.Models;
using DOIFinder.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace DOIFinder.Controllers;

public sealed class UploadController : Controller
{
    private const long MaxFileSizeBytes = 52_428_800; // 50 MB

    private readonly FileStorage _fileStorage;
    private readonly DocumentProcessor _docProcessor;
    private readonly JobStore _store;
    private readonly StorageOptions _storageOpts;

    public UploadController(
        FileStorage fileStorage,
        DocumentProcessor docProcessor,
        JobStore store,
        IOptionsMonitor<StorageOptions> storageOpts)
    {
        _fileStorage  = fileStorage;
        _docProcessor = docProcessor;
        _store        = store;
        _storageOpts  = storageOpts.CurrentValue;
    }

    [HttpGet]
    public IActionResult Index() => View();

    [HttpPost("/api/upload")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Upload(IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "Please select a file." });

        if (!file.FileName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Only .docx files are supported." });

        if (file.Length > MaxFileSizeBytes)
            return BadRequest(new { error = "File exceeds the 50 MB limit." });

        if (_store.StoredJobCount() >= _storageOpts.MaxStoredFiles)
            return StatusCode(429, new { error = $"Storage limit reached ({_storageOpts.MaxStoredFiles} jobs). Please wait for existing jobs to expire." });

        var job = new ProcessingJob { OriginalFileName = Path.GetFileName(file.FileName) };

        // Read references from the upload stream, rewind, then save — avoids a second file open
        await using var stream = file.OpenReadStream();
        var references = _docProcessor.ReadReferences(stream).ToList();
        stream.Position = 0;
        await _fileStorage.SaveUploadAsync(job.Id, stream, ct);

        job.TotalReferences = references.Count;
        job.Status          = JobStatus.Pending;

        await _store.SaveJobAsync(job, ct);
        await _store.SaveReferencesAsync(job.Id, references, ct);
        await _store.EnqueueAsync(job.Id, ct);

        return Ok(new { jobId = job.Id });
    }
}
