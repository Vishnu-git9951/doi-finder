namespace DOIFinder.Models;

public sealed class ProcessingJob
{
    public Guid   Id                  { get; init; }  = Guid.NewGuid();
    public string OriginalFileName    { get; init; }  = string.Empty;
    public JobStatus Status           { get; set; }   = JobStatus.Pending;
    public int    TotalReferences     { get; set; }
    public int    ProcessedReferences { get; set; }
    public int    FailedReferences    { get; set; }
    public string? ErrorMessage       { get; set; }
    public DateTimeOffset  CreatedAt  { get; init; }  = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt  { get; set; }
    public DateTimeOffset? CompletedAt{ get; set; }
    public int    RetryCount          { get; set; }
    public DateTimeOffset? ExpiresAt  { get; set; }
}
