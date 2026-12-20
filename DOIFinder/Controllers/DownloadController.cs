using DOIFinder.Services;
using Microsoft.AspNetCore.Mvc;

namespace DOIFinder.Controllers;

/// <summary>Streams the processed output DOCX file to the browser.</summary>
public sealed class DownloadController : Controller
{
    private readonly FileStorage _fileStorage;

    public DownloadController(FileStorage fileStorage) => _fileStorage = fileStorage;

    /// <summary>
    /// Returns the processed DOCX for download; 404 if the file has expired or never existed.
    /// The file stream is left open — ASP.NET Core disposes it after the response completes.
    /// </summary>
    [HttpGet("/api/download/{jobId:guid}")]
    public async Task<IActionResult> Download(Guid jobId, CancellationToken ct)
    {
        if (!_fileStorage.OutputExists(jobId))
            return NotFound(new { error = "Output file not found. It may have expired or processing is not complete." });

        var stream = await _fileStorage.OpenOutputAsync(jobId, ct);
        return File(stream, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "updated.docx");
    }
}
