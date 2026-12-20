namespace DOIFinder.Models;

public sealed class DoiLookupResult
{
    public string? Doi { get; init; }
    public MatchStatus Status { get; init; }
}
