using Microsoft.Extensions.Options;

namespace DOIFinder.Services;

public sealed class FileStorage
{
    private readonly IOptionsMonitor<StorageOptions> _monitor;
    private StorageOptions _opts => _monitor.CurrentValue;

    public FileStorage(IOptionsMonitor<StorageOptions> options)
    {
        _monitor = options;
        Directory.CreateDirectory(_opts.UploadsPath);
        Directory.CreateDirectory(_opts.OutputsPath);
    }

    private static void GuardPath(string resolvedPath, string expectedBase)
    {
        var full     = Path.GetFullPath(resolvedPath);
        var baseNorm = Path.GetFullPath(expectedBase) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(baseNorm, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Path traversal detected: '{resolvedPath}'");
    }

    public async Task SaveUploadAsync(Guid jobId, Stream content, CancellationToken ct = default)
    {
        var dir = Path.Combine(_opts.UploadsPath, jobId.ToString());
        GuardPath(dir, _opts.UploadsPath);
        Directory.CreateDirectory(dir);
        await using var fs = new FileStream(Path.Combine(dir, "original.docx"), FileMode.Create, FileAccess.Write, FileShare.None);
        await content.CopyToAsync(fs, ct);
    }

    public async Task SaveOutputAsync(Guid jobId, Stream content, CancellationToken ct = default)
    {
        var dir = Path.Combine(_opts.OutputsPath, jobId.ToString());
        GuardPath(dir, _opts.OutputsPath);
        Directory.CreateDirectory(dir);
        await using var fs = new FileStream(Path.Combine(dir, "updated.docx"), FileMode.Create, FileAccess.Write, FileShare.None);
        await content.CopyToAsync(fs, ct);
    }

    public Task<Stream> OpenOutputAsync(Guid jobId, CancellationToken ct = default)
    {
        var path = Path.Combine(_opts.OutputsPath, jobId.ToString(), "updated.docx");
        GuardPath(path, _opts.OutputsPath);
        Stream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Task.FromResult(fs);
    }

    public bool OutputExists(Guid jobId)
    {
        var path = Path.Combine(_opts.OutputsPath, jobId.ToString(), "updated.docx");
        try { GuardPath(path, _opts.OutputsPath); } catch { return false; }
        return File.Exists(path);
    }
}
